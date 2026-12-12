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
aspire_version="17.0.1"
export ASPIRE_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
export PATH="$PATH:$HOME/.dotnet/tools"

if ! command -v aspire >/dev/null; then
  dotnet tool install --global Aspire.Cli --version "$aspire_version"
fi

cleanup() {
  (cd "$apphost" && aspire stop --non-interactive --nologo >/dev/null 2>&1) || true
  git -C "$root" checkout -- "$apphost/aspire.config.json" 2>/dev/null || true
  rm -f "$apphost/nuget.config"
  rm -rf "$feed"
}
trap cleanup EXIT

echo "Packing ApimLocal.Aspire.Hosting"
dotnet pack "$root/src/Aspire/ApimLocal.Aspire.Hosting" -c Release -o "$feed" -nologo -v q
package="$(basename "$(ls "$feed"/ApimLocal.Aspire.Hosting.*.nupkg)" .nupkg)"
version="${package#ApimLocal.Aspire.Hosting.}"
echo "  $version"

cd "$apphost"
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
