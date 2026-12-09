#!/usr/bin/env bash
# End-to-end identity mapping checks. Requires dotnet, curl, and jq.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
test_dir="$(mktemp -d "${TMPDIR:-/tmp}/apim-local-identity.XXXXXXXX")"
test_dir="$(cd "$test_dir" && pwd -P)"
pid=""
cleanup() {
  if [[ -n "$pid" ]]; then
    kill "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
  fi
  rm -rf "$test_dir"
}
trap cleanup EXIT

mkdir -p "$test_dir/artifacts/apis/test" "$test_dir/artifacts/apis/required" "$test_dir/artifacts/groups/partners" \
  "$test_dir/artifacts/users/alice" "$test_dir/artifacts/subscriptions/extracted" "$test_dir/artifacts/subscriptions/override"
cat > "$test_dir/artifacts/apis/test/apiInformation.json" <<'EOF'
{"properties":{"path":"identity-test","subscriptionRequired":false}}
EOF
cat > "$test_dir/artifacts/apis/required/apiInformation.json" <<'EOF'
{"properties":{"path":"required","subscriptionRequired":true}}
EOF
cat > "$test_dir/artifacts/apis/test/policy.xml" <<'EOF'
<policies>
  <inbound>
    <return-response>
      <set-body>@(context.User == null ? "anonymous" : context.User.Id + "|" + context.User.Email + "|" + context.User.FirstName + "|" + context.User.Groups.First().Id + "|" + context.User.Groups.First().Name + "|" + context.User.Identities.First().Provider + "|" + context.User.Identities.First().Id)</set-body>
    </return-response>
  </inbound>
</policies>
EOF
cp "$test_dir/artifacts/apis/test/policy.xml" "$test_dir/artifacts/apis/required/policy.xml"
cat > "$test_dir/artifacts/groups/partners/groupInformation.json" <<'EOF'
{"properties":{"displayName":"Extracted Partners"}}
EOF
cat > "$test_dir/artifacts/users/alice/userInformation.json" <<'EOF'
{"properties":{"email":"alice@example.test","firstName":"Extracted","identities":[{"provider":"aad","id":"external-alice"}]}}
EOF
cat > "$test_dir/artifacts/subscriptions/extracted/subscriptionInformation.json" <<'EOF'
{"properties":{"scope":"/apis","state":"active","ownerId":"/service/example/users/alice"}}
EOF
cat > "$test_dir/artifacts/subscriptions/override/subscriptionInformation.json" <<'EOF'
{"properties":{"scope":"/apis","state":"active","ownerId":"/service/example/users/missing"}}
EOF
cat > "$test_dir/local.yaml" <<'EOF'
groups:
  - name: partners
    displayName: Local Partners
  - name: staff
users:
  - name: ALICE
    firstName: Local
    groups: [PARTNERS]
  - name: bob
    email: bob@example.test
    firstName: Bob
    groups: [staff]
    identities:
      - provider: local
        id: bob-id
subscriptions:
  - name: extracted
    key: extracted-key
    secondaryKey: secondary-key
  - name: ownerless
    key: ownerless-key
    scope: all
  - name: unknown
    key: unknown-key
    scope: all
    ownerId: missing
  - name: override
    key: override-key
    ownerId: /service/example/users/ALICE
  - name: bob-subscription
    key: bob-key
    scope: all
    ownerId: bob
EOF

dotnet build "$root/ApimLocal.sln" --nologo >/dev/null
port="${APIM_IDENTITY_TEST_PORT:-18971}"
base="http://127.0.0.1:$port"
dotnet "$root/src/ApimLocal.Gateway/bin/Debug/net10.0/ApimLocal.Gateway.dll" \
  --urls "$base" --Gateway:ConfigPath="$test_dir/artifacts" \
  --Gateway:LocalSettingsPath="$test_dir/local.yaml" --Gateway:WatchConfig=false \
  > "$test_dir/gateway.log" 2>&1 &
pid=$!
for _ in {1..100}; do
  if curl -fsS "$base/_local/status" > "$test_dir/status.json" 2>/dev/null; then break; fi
  if ! kill -0 "$pid" 2>/dev/null; then cat "$test_dir/gateway.log"; exit 1; fi
  sleep 0.1
done
jq -e --arg dir "$test_dir/artifacts" '.sources | index($dir) != null' "$test_dir/status.json" >/dev/null || {
  echo "Gateway did not load the test configuration:"
  cat "$test_dir/status.json"
  cat "$test_dir/gateway.log"
  exit 1
}
jq -e '.errors == [] and (.warnings | any(contains("owner '\''missing'\''"))) and
  (.users | any(.id == "alice" and .groups == ["PARTNERS"])) and
  (.groups | any(.id == "partners" and .name == "Local Partners"))' "$test_dir/status.json" >/dev/null

expected="alice|alice@example.test|Local|partners|Local Partners|aad|external-alice"
for key in extracted-key secondary-key override-key; do
  actual="$(curl -fsS -H "Ocp-Apim-Subscription-Key: $key" -H "Authorization: Bearer unrelated" "$base/identity-test")"
  [[ "$actual" == "$expected" ]] || { echo "Unexpected identity for $key: $actual"; exit 1; }
done
[[ "$(curl -fsS -H "Ocp-Apim-Subscription-Key: bob-key" "$base/identity-test")" == \
  "bob|bob@example.test|Bob|staff|staff|local|bob-id" ]]
for key in ownerless-key unknown-key invalid-key; do
  [[ "$(curl -fsS -H "Ocp-Apim-Subscription-Key: $key" "$base/identity-test")" == "anonymous" ]]
done
[[ "$(curl -fsS "$base/identity-test")" == "anonymous" ]]
[[ "$(curl -s -o /dev/null -w '%{http_code}' "$base/required")" == "401" ]]
[[ "$(curl -fsS -H "Ocp-Apim-Subscription-Key: extracted-key" "$base/required")" == "$expected" ]]

cat > "$test_dir/local.yaml" <<'EOF'
users:
  - name: invalid
    groups: [missing-group]
EOF
curl -fsS -X POST "$base/_local/reload" | jq -e '.reloaded == false and (.errors | any(contains("missing-group")))' >/dev/null
[[ "$(curl -fsS -H "Ocp-Apim-Subscription-Key: extracted-key" "$base/identity-test")" == "$expected" ]]
echo "Identity mapping checks passed."
