#!/usr/bin/env bash
# Smoke test for the sample config. Start the gateway first, then run: ./scripts/smoke.sh [base-url]
set -uo pipefail

BASE="${1:-http://localhost:8080}"
KEY="Ocp-Apim-Subscription-Key: local-dev-key"
pass=0
fail=0

token() {
  curl -s "$BASE/_local/token?$1" | sed -E 's/.*"access_token":"([^"]+)".*/\1/'
}

# check <name> <expected-status> <curl args...>
check() {
  local name="$1" expected="$2"
  shift 2
  local actual
  actual=$(curl -s -o /dev/null -w "%{http_code}" "$@")
  if [[ "$actual" == "$expected" ]]; then
    echo "  ok    $name ($actual)"
    pass=$((pass + 1))
  else
    echo "  FAIL  $name: expected $expected, got $actual"
    fail=$((fail + 1))
  fi
}

# The Starter product allows 5 calls per 30 seconds. Wait 30 seconds (or restart the gateway) between runs.
STARTER="Ocp-Apim-Subscription-Key: starter-key"
AUTH="Authorization: Bearer $(token 'sub=smoke')"
EXPIRED="Authorization: Bearer $(token 'ttl=-120')"
WRONG_AUD="Authorization: Bearer $(token 'aud=api://other')"

echo "Smoke testing $BASE"
check "missing subscription key"       401 "$BASE/shop/orders/1"
check "invalid subscription key"       401 -H "Ocp-Apim-Subscription-Key: nope" "$BASE/shop/orders/1"
check "missing token"                  401 -H "$KEY" "$BASE/shop/orders/1"
check "expired token"                  401 -H "$KEY" -H "$EXPIRED" "$BASE/shop/orders/1"
check "wrong audience"                 401 -H "$KEY" -H "$WRONG_AUD" "$BASE/shop/orders/1"
check "get-order forwards"             200 -H "$KEY" -H "$AUTH" "$BASE/shop/orders/42"
check "get-order return-response"      404 -H "$KEY" -H "$AUTH" "$BASE/shop/orders/0"
check "check-header rejects text"      415 -H "$KEY" -H "$AUTH" -H "Content-Type: text/plain" -d 'x' "$BASE/shop/orders"
check "create-order sets 201"          201 -H "$KEY" -H "$AUTH" -H "Content-Type: application/json" -d '{"sku":"A"}' "$BASE/shop/orders"
check "unknown route"                  404 "$BASE/does-not-exist"
check "cors preflight"                 200 -X OPTIONS -H "Origin: http://localhost:3000" -H "Access-Control-Request-Method: POST" "$BASE/shop/orders" -H "$KEY"
check "mock-response from spec"        200 -H "$KEY" -H "$AUTH" "$BASE/shop/products"
check "revision 2 route"               200 -H "$KEY" -H "$AUTH" "$BASE/shop;rev=2/orders/1"
check "secondary key"                  200 -H "Ocp-Apim-Subscription-Key: local-dev-key-2" -H "$AUTH" "$BASE/shop/orders/1"
for i in 1 2 3 4 5; do curl -s -o /dev/null -H "$STARTER" -H "$AUTH" "$BASE/shop/products"; done
check "product rate limit (6th call)"  429 -H "$STARTER" -H "$AUTH" "$BASE/shop/products"
check "no product, no rate limit"      200 -H "$KEY" -H "$AUTH" "$BASE/shop/products"

echo
echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
