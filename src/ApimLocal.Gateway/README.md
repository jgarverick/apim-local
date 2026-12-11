# apim-local

A local Azure API Management gateway that runs the policies from an
[APIOps](https://github.com/Azure/apiops) artifacts folder, without an Azure instance. Policy
expressions, `@(...)` and `@{...}`, compile with Roslyn and run as real C#, and saving any artifact
reloads the gateway.

Use it to iterate on policies in seconds instead of deploying to an APIM instance for every change. It
doesn't emulate the management plane or the developer portal.

## Install

The tool needs the [.NET 10 runtime](https://dotnet.microsoft.com/download).

```bash
dotnet tool install --global apim-local
```

## Run

Point it at your artifacts folder and a local settings file with the subscription keys and secret
values your APIs need:

```bash
apim-local --artifacts /path/to/your-repo/artifacts --settings /path/to/your-repo/apim-local.yaml
```

The gateway listens on `http://localhost:8080`. Send requests to your APIs' routes there, and open
`http://localhost:8080/_local/ui` for the control surface: a live request feed with each request's
policy trace, the effective policy for any operation, a console, and run-time policy toggles.

| Option | Does |
| --- | --- |
| `--artifacts <folder>` | Reads APIOps artifacts from this folder |
| `--settings <file>` | Reads local settings, such as subscription keys and named values, from this file |
| `--overrides <file>` | Applies an environment's override file |
| `--port <port>` | Listens on `http://127.0.0.1:<port>`; `0` picks a free port |
| `--key <key>` | Requires this key on the management API |

## Learn more

- [Get started](https://github.com/jgarverick/apim-local/blob/main/docs/getting-started.md), including a sample to try
- [Configure the gateway](https://github.com/jgarverick/apim-local/blob/main/docs/configuration.md): what it reads, and `apim-local.yaml`
- [Supported policies](https://github.com/jgarverick/apim-local/blob/main/docs/policies.md) and [known differences from APIM](https://github.com/jgarverick/apim-local/blob/main/docs/policies.md#known-differences-from-apim)
- [Debug policy expressions](https://github.com/jgarverick/apim-local/blob/main/docs/debugging.md)
- [All options](https://github.com/jgarverick/apim-local/blob/main/docs/reference.md)
- The [APIM Local extension for VS Code](https://marketplace.visualstudio.com/items?itemName=jgarverick.apim-local)
  runs the tool for you, with views, CodeLens, and a debugger for policy expressions
- The same gateway as a container image: `ghcr.io/jgarverick/apim-local`
