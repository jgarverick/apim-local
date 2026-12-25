# Get started

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) or Docker.

## Run the sample

```bash
cd src/ApimLocal.Gateway
dotnet run
```

The gateway listens on `http://localhost:8080`, loads the sample artifacts from `config/`, and
reads local settings from `apim-local.yaml` in the repository root.

## Run against your APIOps repository

1.  Create an `apim-local.yaml` next to your artifacts folder. Start from the one in this
    repository and add the subscription keys and secret values your APIs need. For details, see
    [Local settings](configuration.md#local-settings).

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

## Install a released build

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
[Command-line options](reference.md#command-line-options).

To run the container image:

```bash
docker run --rm -p 8080:8080 \
  -v /path/to/your-repo/artifacts:/config:ro \
  -v /path/to/your-repo/apim-local.yaml:/settings/apim-local.yaml:ro \
  -e Gateway__LocalSettingsPath=/settings/apim-local.yaml \
  ghcr.io/jgarverick/apim-local:latest
```

## Try the sample API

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

1.  With the gateway still running, open another terminal at the repository root and run the
    smoke test to exercise the sample end to end:

    ```bash
    ./scripts/smoke.sh
    ```

    From the repository root, to test user and group mapping in an isolated gateway, run
    `bash scripts/test-identity.sh`. To test token exchange and value caching, run
    `bash scripts/test-oauth.sh`. Both require `jq`.
