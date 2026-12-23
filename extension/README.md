# APIM Local for VS Code

Run a local Azure API Management gateway from your APIOps artifacts without leaving VS Code. Change a
policy, save, and send a request: the gateway reloads, shows you every policy statement it
ran, and stops in the debugger on your policy expressions.

The extension drives [apim-local](https://github.com/jgarverick/apim-local), a gateway that runs APIM
policies, including their C# expressions, without an Azure instance.

![The control surface in an editor panel, with the gateway running in the status bar](https://raw.githubusercontent.com/jgarverick/apim-local/main/docs/images/vscode-control-surface-dark.png)

## Features

- **Run the gateway your way.** Start it as a .NET process or a Docker container, or attach to one that's
  already running. The status bar shows its state, and the control surface opens in an editor panel.
- **See what it runs.** Views for the gateway, APIs, live requests, and policy toggles. Open an
  operation's effective policy with each line's source, or a request's detail with its policy trace.
  Load errors and compile errors show in **Problems** at the policy line.
- **Write policies.** The C# in `@(...)` and `@{...}` highlights as C#, snippets cover every policy
  statement the gateway runs, and CodeLens above each operation's policy opens its effective policy and
  generated code, sends a request, or starts debugging.
- **Send and keep requests.** Send a request to any operation with a subscription key and a dev token.
  Copy any request as curl or `.http`, or export a whole API as a `.http` file.
- **Debug policy expressions.** Set a breakpoint on a policy line and the .NET debugger stops there,
  locally or in a container, with `context` and your variables in view.

![Sending a request, then opening a policy step from its trace](https://raw.githubusercontent.com/jgarverick/apim-local/main/docs/images/vscode-demo-send-request.gif)

![A typo in a policy expression shows up in Problems on save, and fixing it clears the error](https://raw.githubusercontent.com/jgarverick/apim-local/main/docs/images/vscode-demo-hot-reload.gif)

![Setting a breakpoint in a policy file, attaching the debugger, and stopping on the expression](https://raw.githubusercontent.com/jgarverick/apim-local/main/docs/images/vscode-demo-debugging.gif)

## Requirements

You need one of these, depending on the mode:

- **Local mode:** the [.NET 10 runtime](https://dotnet.microsoft.com/download), plus the gateway as the
  `apim-local` .NET tool (`dotnet tool install --global apim-local`), a built `ApimLocal.Gateway.dll`,
  or the gateway's project.
- **Docker mode:** Docker, with the `ghcr.io/jgarverick/apim-local` image.
- **Attach mode:** a gateway that's already running, and its URL.
- **Aspire:** an AppHost that uses the `ApimLocal.Aspire.Hosting` package, version 1.3.0 or later. The
  extension finds its gateway, with no settings.

To debug policy expressions, you also need the
[C# extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp).

## Get started

1.  Open the folder with your APIOps artifacts. The extension finds the first folder with an `apis`
    folder and a `policy.xml` file, and the `apim-local.yaml` next to it.
1.  Select **APIM Local** in the status bar, and then select **Start**.
1.  Open an operation's `policy.xml` and select **Send request** above it.

## Learn more

- [The full guide](https://github.com/jgarverick/apim-local/blob/main/docs/vscode-extension.md): views, effective policies, request details, sending and
  exporting requests, and debugging
- [Modes](https://github.com/jgarverick/apim-local/blob/main/docs/vscode-extension.md#modes), [settings](https://github.com/jgarverick/apim-local/blob/main/docs/vscode-extension.md#settings), and
  [commands](https://github.com/jgarverick/apim-local/blob/main/docs/vscode-extension.md#commands)
- [Security](https://github.com/jgarverick/apim-local/blob/main/docs/vscode-extension.md#security) and [remote development](https://github.com/jgarverick/apim-local/blob/main/docs/vscode-extension.md#remote-development)
- [The apim-local docs](https://github.com/jgarverick/apim-local/blob/main/docs/README.md): configuring the gateway, supported policies, and the control
  surface
- [Report an issue](https://github.com/jgarverick/apim-local/issues)
