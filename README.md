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

### Install a released build

Each version tag publishes the gateway as a .NET tool and as a container image for
`linux/amd64` and `linux/arm64`, and the VS Code extension, which runs either one for you. You
don't need a clone of this repository for any of them. To get the extension, search for
**APIM Local** in VS Code's Extensions view.

To install the .NET tool, which needs the .NET 10 runtime:

```bash
dotnet tool install --global apim-local
apim-local --artifacts /path/to/your-repo/artifacts --settings /path/to/your-repo/apim-local.yaml
```

Pass `--artifacts` when you run the tool. The default artifacts path is relative to the current
folder, which only suits a clone of this repository. For the other options, see
[Command-line options](#command-line-options).

To run the container image:

```bash
docker run --rm -p 8080:8080 \
  -v /path/to/your-repo/artifacts:/config:ro \
  -v /path/to/your-repo/apim-local.yaml:/settings/apim-local.yaml:ro \
  -e Gateway__LocalSettingsPath=/settings/apim-local.yaml \
  ghcr.io/jgarverick/apim-local:latest
```

To cut a release, push a tag such as `v1.0.0`. The `Release` workflow builds everything at the tag's
version and checks that the tool and the image report it. Once every part builds, it publishes:

- The .NET tool to NuGet
- The image to GitHub Container Registry, tagged with the version and `latest`
- The VS Code extension to the Visual Studio Marketplace and Open VSX
- A GitHub release with the `.nupkg` and `.vsix` attached

A tag with a pre-release suffix, such as `v1.1.0-rc.1`, publishes the tool and the image and makes a
pre-release on GitHub with the `.vsix` attached, but doesn't publish the extension: the Marketplace and
Open VSX accept only `major.minor.patch` versions. To build everything without publishing, run the
workflow manually and enter a version.

No publishing keys for NuGet or the Marketplace are stored in the repository: both use trusted
publishing, which exchanges the workflow's GitHub token for a short-lived key. Before the first
release:

1.  On nuget.org, open your user menu, select
    [**Trusted Publishing**](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing), and create
    a policy with these values:

    - **Repository Owner:** `jgarverick`
    - **Repository:** `apim-local`
    - **Workflow File:** `release.yml`
    - **Environment:** leave empty

1.  In the repository's **Settings** > **Secrets and variables** > **Actions**, add a
    `NUGET_USER` secret with your nuget.org profile name, not your email address.
1.  In the [Visual Studio Marketplace publisher management page](https://marketplace.visualstudio.com/manage),
    open the `jgarverick` publisher, select **Trusted Publishing**, and create a policy with the same
    repository owner, repository, and workflow, and no environment.
1.  Optional: to publish to [Open VSX](https://open-vsx.org), for VSCodium and other editors that
    use it, sign in there with GitHub, sign the publisher agreement, create the `jgarverick`
    namespace, and add an access token as the `OVSX_PAT` secret. Without the secret, the workflow
    skips Open VSX.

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

    To test user and group mapping in an isolated gateway, run
    `bash scripts/test-identity.sh`. To test token exchange and value caching, run
    `bash scripts/test-oauth.sh`. Both require `jq`.

## Continuous integration

GitHub Actions builds the .NET 10 solution and runs the identity, OAuth, and sample smoke
tests on pushes and pull requests. The pull-request review agent uses
[GitHub Agentic Workflows](https://github.github.com/gh-aw/) and posts non-blocking review
feedback. Configure `COPILOT_GITHUB_TOKEN` as a repository Actions secret with access to
Copilot before enabling the agent. By default, the agent runs only for pull requests from
the same repository. After editing its Markdown source, run `gh aw compile pr-review` and
commit the regenerated lock file.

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
├── groups/<name>/groupInformation.json
├── users/<name>/userInformation.json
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
| Users and groups | User profiles and groups can be read from artifacts or defined locally. A subscription's owner is available as `context.User`, including explicitly configured group memberships and identities. |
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
    ownerId: local-alice
  - name: local-dev
    key: local-dev-key
    secondaryKey: local-dev-key-2
    scope: all

# Group names match artifact folder names. Local entries can add or override groups.
groups:
  - name: partners
    displayName: Partners

# Local users can supplement user artifacts. Groups and identities replace the corresponding
# extracted lists when supplied; they are not inferred from bearer tokens.
users:
  - name: local-alice
    email: alice@example.test
    firstName: Alice
    lastName: Example
    groups: [partners]
    identities:
      - provider: local
        id: alice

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

### Local OAuth emulator

The emulator is **disabled by default**. To enable it, configure local clients in
`apim-local.yaml` and provide `jwt-signing-key` as a base64-encoded key of at least 32 bytes:

```yaml
oauthEmulator:
  clients:
    - clientId: local-client
      clientSecret: "{#LOCAL_OAUTH_CLIENT_SECRET#}"
      audiences: [api://backend]
      scopes: [read]
```

Set `LOCAL_OAUTH_CLIENT_SECRET` in the gateway's environment. Keep real credentials out of
source control. `audiences` is required; `scopes` is optional and is an allowlist.
The emulator only allows explicitly configured audiences and scopes.

`POST /_local/oauth/token` accepts URL-encoded OAuth requests with either HTTP Basic or form
client credentials. It supports `grant_type=client_credentials` and RFC 8693
`urn:ietf:params:oauth:grant-type:token-exchange`. Both require a permitted `audience`.
For exchange, provide `subject_token` and `subject_token_type` (`access_token` or `jwt` URN).
Only HS256 subject tokens matching the local `jwt-signing-key`, `jwt-issuer`, and
`jwt-audience` are accepted. The issuer and subject audience use the same defaults as
`/_local/token` if not specified. The issued token contains the subject, requested audience
and allowed scopes; other subject claims are not copied. Tokens last at most five minutes,
and exchanged tokens never outlive their subject token.

This is a development simulator, **not an authorization server for real users or production**.
The existing token minter can issue arbitrary local subjects and claims; the emulator checks
the configured client's scope allowlist, not the subject's authorization. It doesn't support
discovery, refresh tokens, actor tokens, delegation, resource indicators, or external issuers.
See `scripts/test-oauth.sh` for runnable policies using both grants.

> [!CAUTION]
> Keep `apim-local.yaml` out of source control if it holds real secrets. For shared defaults,
> commit a copy without secrets and supply the rest with a publisher override file and
> environment variables.

The `ownerId` on a local subscription overrides its extracted `ownerId`; either a user name
or an ARM user resource ID is accepted. If the owner is missing or cannot be found,
`context.User` is null (and an unresolved owner produces a warning). Memberships are
explicit: built-in groups are not assigned automatically, and unknown groups fail the reload.
User identities are descriptive metadata, not authentication providers. Neither these mappings
nor group membership enforce product access, authenticate a caller, or link JWT subjects to users.
The existing token endpoint remains a development token minter, not an identity provider.

## Control surface

The gateway serves a control surface at `http://localhost:8080/_local/ui`. It's a single page
built into the gateway, with no external dependencies, so it works offline and in containers.

![The control surface's Requests view, with a request's policy trace and stages](docs/images/control-surface-requests-dark.png)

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
> The control surface and local API expose subscription keys, tokens, user information, and
> named values, including secrets from `apim-local.yaml`. They're meant for local development
> only, so don't expose the gateway's port beyond your machine.

## VS Code extension

The [APIM Local extension](extension/README.md) starts the gateway from VS Code as the .NET tool, a
DLL, a project, or a container, or attaches to one that's already running. It shows the gateway's
state in the status bar, and adds views for the gateway, APIs, live requests, and policy toggles.
It opens effective policies as documents with each line's source, shows request details with the
policy trace, puts load errors in Problems at the policy line, and opens the control surface in an
editor panel.

![VS Code with the control surface in an editor panel and the gateway running in the status bar](docs/images/vscode-control-surface-dark.png)

To try it before it's on the Marketplace, download the `vsix` artifact from a CI run and install it
with **Extensions: Install from VSIX...** in the Command Palette.

## Screenshots

`docs/images` holds screenshots of the control surface and the extension, in dark and light themes,
for docs and posts. To capture them again after a UI change:

1.  Set up a workspace with an `artifacts` folder and `apim-local.yaml`, such as a copy of `config/`
    and the sample settings. The folder name appears in the images.
1.  For the control surface, start the gateway against it, then run
    `python3 scripts/screenshots.py`. It needs Playwright for Python and Chrome or Chromium.
1.  For the extension, install the `apim-local` tool so it's on `PATH`, run the extension's
    integration tests once so VS Code is downloaded, and then run this from `extension/`:

    ```bash
    npm run build && npx vsce package --no-dependencies
    npm run screenshots -- --workspace /path/to/workspace --theme dark --vsix apim-local-*.vsix
    ```

    Run it as a normal user, and under `xvfb-run` on Linux without a display.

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
`apis/shop/operations/get-order.g.cs`. All files compile into one assembly per generation. The
gateway writes it to `.apim-local/generated/bin/` with its PDB next to it, and loads it into a
collectible `AssemblyLoadContext`. Debuggers find the symbols there the same way they do for any
other DLL.

### Debug in VS Code

The repository includes `.vscode/launch.json` and `.vscode/tasks.json` for the
[C# extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp).

1.  In **Run and Debug**, select **Gateway (launch)** and press F5. The task builds the gateway
    and starts it under the debugger. To debug a gateway that's already running, use
    **Gateway (attach)** instead and pick the `ApimLocal.Gateway` process.
1.  After the gateway loads its configuration, open the generated file for the policy, such as
    `.apim-local/generated/apis/shop/operations/get-order.g.cs`, and set a breakpoint in a method.
1.  Send a request that runs the policy, from the control surface's **Console** or with curl. The
    debugger stops in the expression, with `context` and your locals available.

In Visual Studio or Rider, open `ApimLocal.sln`, start the gateway with the debugger, and follow
the same steps. You can also put `System.Diagnostics.Debugger.Break();` in an `@{...}` block.

Exceptions thrown by an expression include the generated file and line in their stack trace,
which the gateway writes to its log.

### Break in the policy XML

To set breakpoints in the policy files themselves instead of the generated files, set
`Gateway:ExpressionSourceMapping` to `policy`. The gateway then wraps each expression in `#line`
directives that point at its lines in the policy file, and hides the generated method's braces
from the debugger:

```csharp
public static object Line9_SetVariable(GatewayContext context)
#line hidden
{
#line 9 "/path/to/artifacts/apis/shop/operations/get-order/policy.xml"
    return context.Request.MatchedParameters["orderId"];
#line hidden
}
#line default
```

The debugger stops on the policy line where the expression's code starts, and steps through a
multi-line `@{...}` block line by line. Locals, `context`, and hot reload work the same way as with
the generated files.

1.  In VS Code, set `"debug.allowBreakpointsEverywhere": true` in your settings, because VS Code
    doesn't allow breakpoints in XML files otherwise.
1.  Select **Gateway (launch, break in policy XML)** in **Run and Debug** and press F5.
1.  Set a breakpoint on the line of an expression in a `policy.xml` file. For an `@{...}` block,
    use a line of code inside the block, not the line with `@{`.

`GET /_local/api/expressions` reports the line each expression's code starts on as `codeLine`.

> [!NOTE]
> The PDB records the policy path as the gateway sees it. In Docker, that's a path under
> `/config`, so map it to your local folder with the debugger's source file map. The
> end-to-end test covers netcoredbg. The VS Code C# debugger and Visual Studio aren't tested yet.

### Hot reload and breakpoints

Editing a policy doesn't need a restart. On reload, the gateway regenerates the sources, compiles
them in the running process, loads the new generation, and unloads the old one after in-flight
requests finish. If the expressions didn't change, for example after an edit to
`apim-local.yaml`, the gateway reuses the existing assembly.

Only the generated files whose policies changed are rewritten, so breakpoints in other files keep
their lines. If you edit the policy that holds a breakpoint, set the breakpoint again in the
regenerated file. The PDB embeds each generation's source, so the debugger always shows the code
that's actually running.

Debuggers differ in how they handle a new generation within one debugging session. Visual Studio
and the VS Code C# debugger rebind breakpoints when a module loads. netcoredbg binds a source file
to the first module that contains it, so after a reload, start a new netcoredbg session to break
in the new code.

> [!NOTE]
> Generated files are rewritten on every reload, so edit the policy XML, not the `.g.cs` file. Add
> `.apim-local/` to your repository's `.gitignore`.

### Test debugging end to end

`scripts/debug-test.py` checks the whole debugging path with
[netcoredbg](https://github.com/Samsung/netcoredbg), an open-source .NET debugger that speaks the
Debug Adapter Protocol. It attaches to a running gateway, sets breakpoints in the generated
sources, sends requests, and checks that the debugger stops with `context` and locals available.
Then it edits a policy, waits for the hot reload, and checks that a breakpoint stops in the new
generation.

1.  Download netcoredbg for your platform from its
    [releases page](https://github.com/Samsung/netcoredbg/releases).
1.  Start the gateway with the sample configuration.
1.  From the repository root, run the test with the gateway's process ID:

    ```bash
    python3 scripts/debug-test.py --netcoredbg /path/to/netcoredbg --pid <gateway process id>
    ```

    For a gateway started with `Gateway:ExpressionSourceMapping=policy`, add `--mapping policy`
    to set the breakpoints in the policy XML instead.

The script needs Python 3.9 or later and no other packages. It restores the policy file it edits.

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
| `include-fragment` | Inlined at load time. |

These policies load but are skipped, with a warning at load time: response `cache-lookup` and `cache-store`,
`log-to-eventhub`, `emit-metric`, the `llm-*` and `azure-openai-*` policies,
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

## Local-only endpoints

| Endpoint | Purpose |
| --- | --- |
| `GET /_local/health` | Liveness check. Never requires a management key. |
| `GET /_local/api/info` | The gateway's identity for tools: version, management `apiVersion`, process ID, runtime, OS, architecture, whether it's in a container, listening URLs, and its artifacts, settings, overrides, and generated paths. |
| `GET /_local/api/expressions` | Every compiled expression in the current generation: its policy file, full path, and line, section, policy, generated file and line, full method name, and whether it's an `@{...}` block. |
| `POST /_local/api/ui-session` | Returns a session, and the page path `/_local/ui?session=...`, for an embedded control surface. Needs the management key when one is set. For details, see [Management key](#management-key). |
| `POST /_local/api/shutdown` | Stops the gateway cleanly, after in-flight requests finish. Returns `202`. |
| `GET /_local/ui` | The control surface. |
| `GET /_local/status` | Sources, routes, products, subscriptions, users, groups, warnings, and load errors. Same as `/_local/api/config`, which also returns `diagnostics`: each error and warning with its severity, code, message, file, full path, line, column, and, for expression compile errors, the generated file and line. |
| `POST /_local/reload` | Reloads on demand. |
| `GET /_local/token` | Mints an HS256 token signed with the `jwt-signing-key` named value. Query parameters: `sub`, `aud`, `iss`, `roles`, `scp`, and `ttl` (a negative value mints an expired token). |
| `POST /_local/token` | Same, with a JSON body: `{ "sub", "aud", "iss", "ttl", "claims": { ... } }`. |
| `POST /_local/oauth/token` | Opt-in OAuth emulator for client credentials and local JWT token exchange. |
| `ANY /_local/echo/{path}` | Echo backend that returns the method, path, query, headers, and body it received. |
| `GET /_local/api/requests` | Recent request summaries, newest first. `GET /_local/api/requests/{id}` returns one with its trace and stage snapshots; `DELETE` clears the log. |
| `GET /_local/api/events` | Server-Sent Events: `request` for each completed request, `config` after each reload (with the expression `generation`), and `cleared`. |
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
| `Gateway:ManagementKey` | Not set | When set, management endpoints require it in the `X-ApimLocal-Key` header. For details, see [Management key](#management-key). |
| `Gateway:ExpressionSourceMapping` | `generated` | Where debuggers show expression code: `generated` for the `.g.cs` files, or `policy` for the policy XML. For details, see [Break in the policy XML](#break-in-the-policy-xml). |
| `Gateway:GeneratedPath` | Not set | Folder for generated expression sources. When it isn't set, the gateway uses `.apim-local/generated` next to the artifacts folder. The Docker image uses `/tmp/apim-local/generated`. |

### Command-line options

These short options set the settings that tools pass most often. The long `--Gateway:*` forms keep working.

| Option | Sets |
| --- | --- |
| `--artifacts <folder>` | `Gateway:ConfigPath` |
| `--settings <file>` | `Gateway:LocalSettingsPath` |
| `--overrides <file>` | `Gateway:OverridesPath` |
| `--generated <folder>` | `Gateway:GeneratedPath` |
| `--key <key>` | `Gateway:ManagementKey` |
| `--port <port>` | Listens on `http://127.0.0.1:<port>`. With `0`, the OS picks a free port. |

### Ready line

When the gateway starts listening, it prints one line to standard output for tools that start it:

```
APIM-LOCAL-READY {"url":"http://127.0.0.1:39101","urls":["http://127.0.0.1:39101"],"pid":4120,"apiVersion":1,"configLoaded":true}
```

With `--port 0`, this line is how a tool learns which port the OS picked.

### Management key

The management API exposes subscription keys, tokens, and secret named values. To require a key on it, set
`Gateway:ManagementKey`. Pass it in the `Gateway__ManagementKey` environment variable rather than with
`--key`, because other processes on the machine can read a command line.

With a key set:

- `/_local/api/*`, `/_local/token`, `/_local/status`, `/_local/reload`, and `/_local/ui` require the key in the
  `X-ApimLocal-Key` header. Without it, they return `401`.
- `/_local/health`, the echo backend, and the OAuth emulator stay open, because discovery, backends, and
  policies call them.
- To open the control surface in a browser, go to `/_local/ui?key=<key>` once. The gateway sets an
  `HttpOnly` cookie and redirects to `/_local/ui`, so the page and its live feed work without the key in
  the address or in page script.
- To embed the control surface in another page, such as an editor webview, call
  `POST /_local/api/ui-session` with the key and load the `path` it returns. Browsers don't set the
  key's `SameSite=Strict` cookie in an embedded frame, so the page sends the session in the
  `X-ApimLocal-Session` header instead, and in the address for its live feed. Sessions last until the
  gateway stops, and they don't reveal the key.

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

## Ideas for next steps

-   Add `retry` for policies that need transient-failure handling.
-   Add a test harness on `WebApplicationFactory<Program>` that runs policies in unit tests.
-   Read SOAP operations from WSDL so SOAP APIs get operation-level policies.
