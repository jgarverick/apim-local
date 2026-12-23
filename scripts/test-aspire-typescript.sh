#!/usr/bin/env bash
# Runs samples/aspire-apim-local/AppHost.TypeScript against the hosting package built from this repository:
# packs ApimLocal.Aspire.Hosting into a local feed, generates the TypeScript API from it, type-checks the
# AppHost, starts it with the gateway project, and calls the Catalog API through the Storefront.
#
# Needs the .NET 10 SDK, Node.js 22, and the Aspire CLI (installed if it's missing).
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
apphost="$root/samples/aspire-apim-local/AppHost.TypeScript"
feed="$(mktemp -d)"
aspire_version="17.0.2"
aspire_config="$apphost/aspire.config.json"
nuget_config="$apphost/nuget.config"
aspire_backup="$feed/aspire.config.json"
nuget_backup="$feed/nuget.config"
had_aspire_config=0
had_nuget_config=0
restore_configs=0
export ASPIRE_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
export PATH="$PATH:$HOME/.dotnet/tools"

cleanup() {
  local exit_code=$?
  local cleanup_error=0
  trap - EXIT

  (cd "$apphost" && aspire stop --non-interactive --nologo >/dev/null 2>&1) || true
  if (( restore_configs )); then
    if (( had_aspire_config )); then
      cp -p "$aspire_backup" "$aspire_config" || cleanup_error=1
    else
      rm -f "$aspire_config" || cleanup_error=1
    fi
    if (( had_nuget_config )); then
      cp -p "$nuget_backup" "$nuget_config" || cleanup_error=1
    else
      rm -f "$nuget_config" || cleanup_error=1
    fi
  fi

  if (( cleanup_error )); then
    echo "Could not restore the test configuration files; backups remain in $feed." >&2
  else
    rm -rf "$feed" || cleanup_error=1
  fi
  if (( exit_code == 0 && cleanup_error )); then
    exit_code=1
  fi
  exit "$exit_code"
}
trap cleanup EXIT

if [[ -e "$aspire_config" || -L "$aspire_config" ]]; then
  cp -p "$aspire_config" "$aspire_backup"
  had_aspire_config=1
fi
if [[ -e "$nuget_config" || -L "$nuget_config" ]]; then
  cp -p "$nuget_config" "$nuget_backup"
  had_nuget_config=1
fi

if ! command -v aspire >/dev/null; then
  dotnet tool install --global Aspire.Cli --version "$aspire_version"
fi

echo "Packing ApimLocal.Aspire.Hosting"
dotnet pack "$root/src/Aspire/ApimLocal.Aspire.Hosting" -c Release -o "$feed" -nologo -v q
package="$(basename "$(ls "$feed"/ApimLocal.Aspire.Hosting.*.nupkg)" .nupkg)"
version="${package#ApimLocal.Aspire.Hosting.}"
echo "  $version"

cd "$apphost"
restore_configs=1
cat > nuget.config <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="local" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF
node -e '
  const fs = require("fs");
  const config = JSON.parse(fs.readFileSync("aspire.config.json", "utf8"));
  config.packages["ApimLocal.Aspire.Hosting"] = process.argv[1];
  fs.writeFileSync("aspire.config.json", JSON.stringify(config, null, 2) + "\n");
' "$version"

echo "Generating the TypeScript API"
npm ci --no-audit --no-fund --silent
aspire restore --non-interactive --nologo
grep -q "addApimLocal(name: string" .aspire/modules/aspire.mts

echo "Type-checking the AppHost"
npx tsc -p tsconfig.apphost.json --noEmit

echo "Starting the AppHost"
APIM_LOCAL_MODE=project env "Parameters__apim-key=ts-sample-key" aspire start --non-interactive --nologo
aspire wait apim --status healthy --timeout 300 --non-interactive --nologo
aspire wait storefront --status up --timeout 120 --non-interactive --nologo

url="$(aspire describe storefront --format Json --non-interactive --nologo | node -e '
  let text = ""; process.stdin.on("data", d => text += d).on("end", () => {
    const json = JSON.parse(text.slice(text.indexOf("{")));
    const resource = (json.resources ?? [json])[0];
    console.log(resource.urls.find(u => u.url.startsWith("http")).url);
  });')"
echo "Calling the Catalog API through the Storefront at $url"
body="$(curl -fsS --retry 10 --retry-delay 2 --retry-all-errors "$url/")"
echo "  $body"
echo "$body" | grep -q '"subscription":"local-dev"'
echo "TypeScript AppHost test passed."
