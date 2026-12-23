# APIM Local for VS Code

Run a local Azure API Management gateway from your APIOps artifacts without leaving VS Code. Start it
as a .NET process or a Docker container, or attach to one that's already running, then watch its
state in the status bar and open its control surface in an editor panel.

The extension drives [apim-local](README.md), a gateway that runs your APIM policies locally, with hot
reload and debuggable policy expressions.

![The control surface in an editor panel, with the gateway running in the status bar](images/vscode-control-surface-dark.png)

## Requirements

You need one of these, depending on the mode:

- **Local mode:** the [.NET 10 runtime](https://dotnet.microsoft.com/download), plus the gateway as
  the `apim-local` .NET tool (`dotnet tool install --global apim-local`), a built
  `ApimLocal.Gateway.dll`, or the gateway's project.
- **Docker mode:** Docker, with the `ghcr.io/jgarverick/apim-local` image.
- **Attach mode:** a gateway that's already running, and its URL.

## Get started

1.  Open the folder with your APIOps artifacts. The extension finds the first folder with an `apis`
    folder and a `policy.xml` file, and the `apim-local.yaml` next to it.
1.  Select **APIM Local** in the status bar, and then select **Start**.
1.  When the status bar shows **running**, select it again and choose **Open control surface**.

If a gateway is already running on the configured port, for example one you started from a terminal,
the extension offers to attach to it instead of starting another.

## Write policies

The extension helps in any `policy.xml` file, whether or not the gateway is running:

- **Expression highlighting.** The C# in `@(...)` and `@{...}` highlights as C#, in attribute values and
  in element text, and the XML around it stays XML.
- **Snippets.** Type a statement's name, such as `set-header`, `choose`, `validate-jwt`, or
  `rate-limit-by-key`, or type `apim-` to list them all. There's one for each statement the gateway
  runs, and `policies` inserts a whole policy document.
- **CodeLens.** Above an operation's policy: **Effective policy**, **Generated code** when the policy has
  expressions, **Send request**, and **Debug**. While the gateway is stopped, the only lens starts it.
  Turn the lenses off with `apimLocal.codeLens.enabled`.

## Views

Select **APIM Local** in the activity bar for four views of the running gateway:

| View | Shows | Actions |
| --- | --- | --- |
| **Gateway** | Mode and URL, sources, the expression generation, and subscriptions with their keys | Start, stop, restart, reload, open the control surface, copy a key, mint a dev token, reset rate limits |
| **APIs** | Each API with its route, revision, and version, then its operations as `GET /orders/{orderId}`, then their products | Open the effective policy, the policy file, or the generated code, send a request, and export requests as a `.http` file |
| **Requests** | The live request feed, newest first: status, method, path, API, operation, time | Filter by text or status class (`4xx`), open a request's detail, replay it, copy it as curl or as a `.http` request |
| **Policies** | Every policy statement in the configuration, with a checkbox each | Turn a policy off until the gateway restarts, the same as the control surface's **Controls** |

![The APIM Local views next to an operation's effective policy](images/vscode-effective-policy-dark.png)

### Effective policies

Select an operation in the **APIs** view to open its effective policy: the merged XML after `<base />`,
fragments, and named values, as a read-only document. Each line shows the file and line it came from,
color-coded by scope (global, product, API, operation, or fragment). Use **Go to Definition** (F12) on a
line to open its source. Open documents refresh when the gateway reloads. Under an operation, select a
product for the effective policy with that product.

### Request details

Select a request in the **Requests** view for its detail: the policy trace, with each statement's
section, source, and timing, and the four stages (client request, backend request, backend response,
and client response). Headers that policies added, changed, or removed are marked. Source labels and
file locations in errors open in the editor.

![A request's detail, with its policy trace](images/vscode-request-detail-dark.png)

### Problems

The gateway's load errors and warnings appear in the **Problems** panel at the policy file and line. A
compile error in a policy expression links to the expression in the generated code. The gateway reloads
when you save, so fixing a problem and saving clears it.

![A typo in a policy expression shows up in Problems on save, and fixing it clears the error](images/vscode-demo-hot-reload.gif)

### Send requests

**APIM Local: Send Request**, or the send button on an operation, asks for the operation's template
parameters, a subscription key, and whether to mint a dev token, and for a body when the method takes
one. It adds the API's version in the header or query string the API is versioned by, then opens the
request's detail. **APIM Local: Mint a Dev Token** copies a token with the subject and roles you enter.

To keep requests, right-click an API or an operation in the **APIs** view and select **Export as .http
File**. The file has a request for each operation, with the gateway URL, the subscription key, a dev
token if you want one, and each URL parameter as variables at the top, so you change them in one place.
Parameters start with the values you last sent. Send the requests with the
[REST Client](https://marketplace.visualstudio.com/items?itemName=humao.rest-client) extension, or open
the file in Visual Studio. Dev tokens expire, so mint a new one when requests start returning `401`.
For a request you already sent, **Copy as curl** and **Copy as .http** in the **Requests** view and the
request's detail copy it exactly as it went.

![Sending a request, then opening a policy step from its trace](images/vscode-demo-send-request.gif)

## Debug policy expressions

Set a breakpoint on a policy expression's line in a `policy.xml` file, in an API, operation, product,
or fragment, and run **APIM Local: Debug Gateway**, or select the debug button in the Gateway view.
The next request that runs the expression stops there, with `context` and your variables in the
**Variables** view, and the **Debug Console** evaluates C# against them. Step through an `@{...}`
block line by line in the policy file itself.

![Setting a breakpoint in a policy file, attaching the debugger, and stopping on the expression](images/vscode-demo-debugging.gif)

- **Local mode:** The command starts the gateway if it isn't running, and attaches the C# extension's
  .NET debugger to it. If the C# extension isn't installed, the command offers to install it; everything
  else works without it.
- **Docker mode:** The first time, the command downloads Microsoft's .NET debugger (`vsdbg`) for the
  container's architecture into the extension's storage, then copies it into the container and attaches
  through `docker exec`. On macOS and Linux, the container sees your files at their own paths, so
  breakpoints bind exactly as they do locally. `vsdbg`'s license allows it only with Microsoft's builds of
  Visual Studio Code, so Docker debugging isn't available in other builds; use local mode there.
- **Aspire:** If an Aspire AppHost is running a gateway on the workspace's artifacts, the command attaches
  to that gateway instead of starting another. If the AppHost runs other artifacts in the workspace, select
  **Attach to Aspire** first.
- **Hot reload:** Save a policy while debugging, and the gateway reloads it. Your breakpoints bind to
  the new code in the same debug session.
- **Stop:** Stopping the gateway ends the debug session. Ending the debug session leaves the gateway
  running.

The gateways the extension starts use `Gateway:ExpressionSourceMapping=policy`, so breakpoints go in
the policy XML. To set them in the generated `.g.cs` files instead, set
`apimLocal.expressionSourceMapping` to `generated` and restart the gateway.

## Modes

| Mode | Runs the gateway as | Stop does |
| --- | --- | --- |
| `local` | A .NET process: the .NET tool, a DLL, or a project with `dotnet run` | A clean shutdown, then a kill after 5 seconds |
| `docker` | A container, with `docker run` or `docker compose` | A clean shutdown, then removes the container |
| `attach` | Whatever already runs it | Disconnects; the gateway keeps running |

To use a gateway that an Aspire AppHost started, select **Attach to Aspire** in the status bar item's
menu or the Gateway view. It needs no settings, and you can use it in any mode. For details, see
[Attach and debug from VS Code](aspire.md#attach-and-debug-from-vs-code).

In Docker mode, the extension mounts your artifacts and `apim-local.yaml` read-only, and
`.apim-local/generated` read-write, so generated expression sources land in your workspace. On macOS
and Linux, the container sees them at the same paths as your machine; on Windows, under `/config` and
`/settings`. It publishes the port on `127.0.0.1` only and maps `host.docker.internal` to your
machine. On Linux, the container runs as your user.

To use your own compose file, set `apimLocal.docker.composeFile`, and pass the extension's key to the
gateway in the service's environment:

```yaml
environment:
  Gateway__ManagementKey: ${APIM_LOCAL_MANAGEMENT_KEY:-}
```

## Settings

| Setting | Default | Description |
| --- | --- | --- |
| `apimLocal.mode` | `local` | `local`, `docker`, or `attach` |
| `apimLocal.artifactsPath` | Detected | The APIOps artifacts folder |
| `apimLocal.localSettingsPath` | Detected | `apim-local.yaml`, in the artifacts folder or its parent |
| `apimLocal.overridesPath` | None | An APIOps publisher override file |
| `apimLocal.port` | `8080` | The port on `127.0.0.1`. `0` picks a free port |
| `apimLocal.autoStart` | `false` | Start the gateway when the workspace opens |
| `apimLocal.generatedPath` | `${workspaceFolder}/.apim-local/generated` | Where generated expression sources go |
| `apimLocal.debugExpressions` | `true` | Compile expressions without optimizations |
| `apimLocal.codeLens.enabled` | `true` | Show **Effective policy**, **Generated code**, **Send request**, and **Debug** above each operation's `policy.xml` |
| `apimLocal.expressionSourceMapping` | `policy` | Where breakpoints go: `policy` for the policy XML, or `generated` for the `.g.cs` files |
| `apimLocal.env` | `{}` | Extra environment variables for the gateway |
| `apimLocal.local.gateway` | `tool` | `tool`, or a path to `ApimLocal.Gateway.dll` or its `.csproj` |
| `apimLocal.local.dotnetPath` | `dotnet` | The `dotnet` executable |
| `apimLocal.docker.image` | `ghcr.io/jgarverick/apim-local:latest` | The image for Docker mode |
| `apimLocal.docker.composeFile` | None | A compose file to use instead of `docker run` |
| `apimLocal.docker.service` | `apim-local` | The compose service that runs the gateway |
| `apimLocal.attach.url` | `http://127.0.0.1:8080` | The gateway to attach to |

Paths can use `${workspaceFolder}`, `${userHome}`, and `${env:NAME}`.

## Commands

All commands are under **APIM Local** in the Command Palette, including **Start Gateway**, **Stop
Gateway**, **Restart Gateway**, **Attach to a Running Gateway**, **Attach to Aspire**, **Reload Configuration**, **Open Control
Surface**, **Debug Gateway**, **Open Effective Policy**, **Open Policy File**, **Open Generated Code**, **Send Request**,
**Export as .http File**, **Mint a Dev Token**, **Reset Rate Limits**, **Show Output**, and **Forget the Attach Management Key**.
Commands that need a running gateway appear only while it runs.

## Security

The gateway's management API can show subscription keys, tokens, and secret named values, so the
extension keeps it local:

- Every gateway the extension starts listens on `127.0.0.1` and gets a random management key, which
  the extension passes in an environment variable rather than on the command line.
- For an attached gateway that needs a key, the extension asks for it once and keeps it in VS Code's
  secret storage. For a gateway that Aspire started, it uses the key in `.apim-local/aspire.json`, and only
  accepts an address on your machine.
- The control surface panel frames the gateway's page with a one-time UI session, so the key never
  reaches a web page. The panel's own page runs no script.
- In an untrusted workspace, you can attach to a gateway but not start one, because starting runs
  policy expressions and, in local mode, possibly a gateway build from the workspace.

## Remote development

The extension runs where your workspace is. With Remote - SSH, WSL, Dev Containers, or Codespaces,
the gateway runs on the remote side next to your artifacts, and the control surface panel reaches it
through VS Code's port forwarding.
