# APIM Local for VS Code

Run a local Azure API Management gateway from your APIOps artifacts without leaving VS Code. Start it
as a .NET process or a Docker container, or attach to one that's already running, then watch its
state in the status bar and open its control surface in an editor panel.

The extension drives [apim-local](https://github.com/jgarverick/apim-local), a gateway that runs your
APIM policies locally, with hot reload and debuggable policy expressions.

![The control surface in an editor panel, with the gateway running in the status bar](https://raw.githubusercontent.com/jgarverick/apim-local/main/docs/images/vscode-control-surface-dark.png)

> [!NOTE]
> This is a preview. It covers running and connecting to the gateway. Native views for APIs and
> requests, Problems integration, and debugging land in later releases.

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

## Modes

| Mode | Runs the gateway as | Stop does |
| --- | --- | --- |
| `local` | A .NET process: the .NET tool, a DLL, or a project with `dotnet run` | A clean shutdown, then a kill after 5 seconds |
| `docker` | A container, with `docker run` or `docker compose` | A clean shutdown, then removes the container |
| `attach` | Whatever already runs it | Disconnects; the gateway keeps running |

In Docker mode, the extension mounts your artifacts read-only at `/config`, mounts `apim-local.yaml`
read-only, and mounts `.apim-local/generated` read-write, so generated expression sources land in
your workspace. It publishes the port on `127.0.0.1` only and maps `host.docker.internal` to your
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
| `apimLocal.env` | `{}` | Extra environment variables for the gateway |
| `apimLocal.local.gateway` | `tool` | `tool`, or a path to `ApimLocal.Gateway.dll` or its `.csproj` |
| `apimLocal.local.dotnetPath` | `dotnet` | The `dotnet` executable |
| `apimLocal.docker.image` | `ghcr.io/jgarverick/apim-local:latest` | The image for Docker mode |
| `apimLocal.docker.composeFile` | None | A compose file to use instead of `docker run` |
| `apimLocal.docker.service` | `apim-local` | The compose service that runs the gateway |
| `apimLocal.attach.url` | `http://127.0.0.1:8080` | The gateway to attach to |

Paths can use `${workspaceFolder}`, `${userHome}`, and `${env:NAME}`.

## Commands

All commands are under **APIM Local** in the Command Palette: **Start Gateway**, **Stop Gateway**,
**Restart Gateway**, **Attach to a Running Gateway**, **Reload Configuration**, **Open Control
Surface**, **Show Output**, and **Forget the Attach Management Key**.

## Security

The gateway's management API can show subscription keys, tokens, and secret named values, so the
extension keeps it local:

- Every gateway the extension starts listens on `127.0.0.1` and gets a random management key, which
  the extension passes in an environment variable rather than on the command line.
- For an attached gateway that needs a key, the extension asks for it once and keeps it in VS Code's
  secret storage.
- The control surface panel frames the gateway's page with a one-time UI session, so the key never
  reaches a web page. The panel's own page runs no script.
- In an untrusted workspace, you can attach to a gateway but not start one, because starting runs
  policy expressions and, in local mode, possibly a gateway build from the workspace.

## Remote development

The extension runs where your workspace is. With Remote - SSH, WSL, Dev Containers, or Codespaces,
the gateway runs on the remote side next to your artifacts, and the control surface panel reaches it
through VS Code's port forwarding.
