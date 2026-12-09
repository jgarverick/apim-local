# Changelog

## 0.1.0 (preview)

- Start, stop, and restart the gateway in local mode (the .NET tool, a DLL, or a project) or Docker
  mode (`docker run` or a compose file), or attach to a running gateway.
- Offer to attach when a gateway already runs on the configured port.
- Show the gateway's state, mode, port, and configuration errors in the status bar, with a quick pick
  of actions.
- Stream the gateway's output to the APIM Local output channel.
- Open the control surface in an editor panel, locally and over remote connections.
