#!/usr/bin/env python3
"""
Captures screenshots of the control surface for the README, docs, and blog posts.

Start the gateway with the sample configuration first, then run from the repository root:

  python3 scripts/screenshots.py [--base-url http://localhost:8080] [--out docs/images]

The script sends a set of sample requests (the same ones as scripts/smoke.sh) so the Requests view
has traffic, then captures each view in dark and light themes at 2x scale. It needs Playwright for
Python (pip install playwright) and Chrome or Chromium; pass --chrome to point at a browser binary.
"""
import argparse
import json
import pathlib
import subprocess
import time
import urllib.request

from playwright.sync_api import sync_playwright

ROOT = pathlib.Path(__file__).resolve().parent.parent


def token(base, query):
    with urllib.request.urlopen(f"{base}/_local/token?{query}", timeout=10) as r:
        return json.loads(r.read())["access_token"]


def send_traffic(base):
    """Runs the smoke test for varied traffic: 2xx, 4xx, a rate limit, a mock response, and a revision."""
    subprocess.run(["bash", str(ROOT / "scripts/smoke.sh"), base], stdout=subprocess.DEVNULL, check=False)
    # Finish with a successful call, so the newest request in the list is a clean 200.
    req = urllib.request.Request(f"{base}/shop/orders/42", headers={
        "Ocp-Apim-Subscription-Key": "local-dev-key",
        "Authorization": "Bearer " + token(base, "sub=josh"),
    })
    urllib.request.urlopen(req, timeout=10).read()


def capture(page, base, out, scheme):
    def shot(name):
        page.wait_for_timeout(400)
        path = out / f"control-surface-{name}-{scheme}.png"
        page.screenshot(path=str(path))
        print(f"  {path.relative_to(ROOT) if path.is_relative_to(ROOT) else path}")

    page.goto(f"{base}/_local/ui#/overview")
    page.wait_for_selector("#cfgPill.ok", timeout=15000)
    shot("overview")

    # Requests: open the detail of the newest successful GET /shop/orders/42.
    page.goto(f"{base}/_local/ui#/requests")
    row = page.locator("#reqRows > *", has_text="/shop/orders/42").first
    row.wait_for(timeout=10000)
    row.click()
    page.wait_for_timeout(600)
    shot("requests")

    # Policies: the effective policy for the get-order operation.
    page.goto(f"{base}/_local/ui#/policies")
    page.select_option("#polApi", "shop")
    page.dispatch_event("#polApi", "change")
    page.select_option("#polOp", "get-order")
    page.dispatch_event("#polOp", "change")
    shot("policies")

    # Console: send a request to get-order and show the response.
    page.goto(f"{base}/_local/ui#/console")
    page.evaluate("prefillConsole('shop', 'get-order')")
    params = page.locator("#cParams input")
    if params.count():
        params.first.fill("42")
        params.first.dispatch_event("input")
    page.locator("#cForm").evaluate("f => f.requestSubmit()")
    page.wait_for_function("document.querySelector('#cOut').innerText.trim().length > 0", timeout=15000)
    shot("console")

    page.goto(f"{base}/_local/ui#/controls")
    shot("controls")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--base-url", default="http://localhost:8080")
    ap.add_argument("--out", default=str(ROOT / "docs/images"))
    ap.add_argument("--chrome", help="Path to a Chrome or Chromium executable")
    ap.add_argument("--width", type=int, default=1440)
    ap.add_argument("--height", type=int, default=900)
    args = ap.parse_args()

    out = pathlib.Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    base = args.base_url.rstrip("/")

    print(f"Sending sample traffic to {base}")
    send_traffic(base)
    time.sleep(1)

    with sync_playwright() as p:
        browser = p.chromium.launch(executable_path=args.chrome) if args.chrome else p.chromium.launch()
        for scheme in ("dark", "light"):
            print(f"Capturing the {scheme} theme")
            ctx = browser.new_context(viewport={"width": args.width, "height": args.height},
                                      device_scale_factor=2, color_scheme=scheme)
            capture(ctx.new_page(), base, out, scheme)
            ctx.close()
        browser.close()


if __name__ == "__main__":
    main()
