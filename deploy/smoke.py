"""Smoke test of the running compose stack: health, demonstration sign-in, the admin API, the proxy, the ledger, the
guardrails and the simulated provider.

Usage: python deploy/smoke.py [--gateway http://localhost:8090] [--provider http://localhost:8091]
The provider key is read from TOLLGATE_PROVIDER_KEY, with the compose default when unset. Standard library only.
The virtual key it creates is never printed, and is revoked at the end. Against a deployment, where the simulated
provider has no public address, pass --provider "" to skip its checks.
"""
import argparse
import json
import os
import secrets
import string
import sys
import time
import urllib.error
import urllib.request


def call(method, url, body=None, token=None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method)
    if data is not None:
        req.add_header("Content-Type", "application/json")
    if token:
        req.add_header("Authorization", f"Bearer {token}")
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            return r.status, dict(r.headers), parse(r.read())
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), parse(e.read())


def parse(raw):
    """JSON when the body is JSON; health endpoints answer in plain text."""
    if not raw:
        return None
    try:
        return json.loads(raw)
    except ValueError:
        return raw.decode(errors="replace")


def usage_of(gateway, token, app_id):
    """Requests and cost of one application today, from the usage summary (read from the ledger)."""
    status, _, summary = call("GET", f"{gateway}/admin/v1/usage/summary?groupBy=application", token=token)
    item = next((i for i in (summary or {}).get("items", []) if i.get("applicationId") == app_id), None)
    return (item["requests"], float(item["costUsd"])) if item else (0, 0.0)


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--gateway", default="http://localhost:8090")
    p.add_argument("--provider", default="http://localhost:8091")
    a = p.parse_args()
    provider_key = os.environ.get("TOLLGATE_PROVIDER_KEY") or "local-provider-only"
    failures = []

    def check(name, ok, detail=""):
        print(f"{'ok  ' if ok else 'FAIL'} {name}{'' if ok else ' - ' + str(detail)}")
        if not ok:
            failures.append(name)
        return ok

    status, _, _ = call("GET", f"{a.gateway}/health/ready")
    check("gateway ready", status == 200, status)

    status, _, body = call("POST", f"{a.gateway}/admin/v1/auth/demo", {"role": "administrator"})
    if not check("demo sign-in as administrator", status == 200 and body and body.get("accessToken"), status):
        return 1
    admin = body["accessToken"]

    status, _, me = call("GET", f"{a.gateway}/admin/v1/auth/me", token=admin)
    check("signed-in user is the administrator", status == 200 and me.get("role") == "Administrator", me)

    status, _, teams = call("GET", f"{a.gateway}/admin/v1/teams?pageSize=100", token=admin)
    names = [t["name"] for t in (teams or {}).get("items", [])]
    check("seeded teams are listed", status == 200 and "Payments" in names, names)

    status, _, apps = call("GET", f"{a.gateway}/admin/v1/applications?pageSize=1", token=admin)
    if not check("applications are listed", status == 200 and apps["items"], status):
        return 1
    app_id = apps["items"][0]["id"]

    status, headers, key = call("POST", f"{a.gateway}/admin/v1/applications/{app_id}/keys", {"name": "smoke-test"}, token=admin)
    secret = (key or {}).get("secret", "")
    check("key created, secret shown once with no-store", status == 201 and secret.startswith("tg_") and len(secret) == 46
          and "no-store" in headers.get("Cache-Control", ""), status)
    status, _, keys = call("GET", f"{a.gateway}/admin/v1/applications/{app_id}/keys", token=admin)
    check("key list shows prefixes only", status == 200 and secret not in json.dumps(keys), status)
    before_requests, before_cost = usage_of(a.gateway, admin, app_id)
    chat = {"model": "chat-default", "messages": [{"role": "user", "content": "Hello"}]}
    status, headers, answer = call("POST", f"{a.gateway}/v1/chat/completions", chat, token=secret)
    check("proxy completion through the gateway", status == 200 and answer["usage"]["total_tokens"] > 0
          and headers.get("x-tollgate-served-by") == "simulated/fake-fast" and "x-tollgate-cost-usd" in headers, status)
    check("rate-limit headers on the response", "x-ratelimit-remaining-requests" in headers and "x-ratelimit-remaining-tokens" in headers,
          sorted(h for h in headers if h.startswith("x-")))
    status, headers, events = call("POST", f"{a.gateway}/v1/chat/completions", {**chat, "stream": True}, token=secret)
    check("proxy stream through the gateway", status == 200 and isinstance(events, str) and events.rstrip().endswith("data: [DONE]")
          and '"usage"' not in events, status)

    # the ledger writer flushes every second: both requests appear in the usage summary within a few seconds
    for _ in range(20):
        after_requests, after_cost = usage_of(a.gateway, admin, app_id)
        if after_requests >= before_requests + 2:
            break
        time.sleep(0.5)
    check("ledger rows of both requests, with cost", after_requests >= before_requests + 2 and after_cost > before_cost,
          (before_requests, after_requests))

    # guardrails: the default policies replace personal data and credentials before the provider (names need the models;
    # patterns do not, so these checks hold with or without models/ mounted)
    token = "gh" + "p_" + "".join(secrets.choice(string.ascii_letters + string.digits) for _ in range(36))
    guarded = {"model": "chat-default", "messages": [{"role": "user", "content": f"Mail dana.lee@example.com, deploy key {token}"}]}
    status, headers, _ = call("POST", f"{a.gateway}/v1/chat/completions", guarded, token=secret)
    summary = headers.get("x-tollgate-guardrails", "")
    check("credential and e-mail replaced (x-tollgate-guardrails)", status == 200 and "secrets=replaced:1" in summary
          and "pii=replaced:1" in summary, (status, summary))
    status, _, policies = call("GET", f"{a.gateway}/admin/v1/policies", token=admin)
    check("policies list their guardrail modes", status == 200 and all(p["guardrails"]["secrets"]["mode"] for p in policies), status)
    status, _, health = call("GET", f"{a.gateway}/health/ready")
    print(f"     readiness: {health if isinstance(health, str) else status} (Degraded when models/ is not mounted)")
    listed = []
    for _ in range(20):
        status, _, page = call("GET", f"{a.gateway}/admin/v1/guardrail-events?applicationId={app_id}&action=replaced", token=admin)
        listed = (page or {}).get("items", [])
        if len(listed) >= 2:
            break
        time.sleep(0.5)
    check("guardrail events listed without values", len(listed) >= 2 and token not in json.dumps(listed)
          and "dana.lee" not in json.dumps(listed), len(listed))

    status, _, _ = call("DELETE", f"{a.gateway}/admin/v1/keys/{key['id']}", token=admin)
    check("key revoked", status == 204, status)
    status, _, refused = call("POST", f"{a.gateway}/v1/chat/completions", chat, token=secret)
    check("revoked key refused at once", status == 401 and refused["error"]["code"] == "invalid_api_key", status)

    status, _, finance = call("POST", f"{a.gateway}/admin/v1/auth/demo", {"role": "finance"})
    status, _, _ = call("POST", f"{a.gateway}/admin/v1/teams", {"name": "not-allowed"}, token=finance["accessToken"])
    check("finance may not create teams", status == 403, status)

    if a.provider:
        chat = {"model": "fake-fast", "messages": [{"role": "user", "content": "Hello"}]}
        status, _, answer = call("POST", f"{a.provider}/v1/chat/completions", chat, token=provider_key)
        check("simulated provider answers with usage", status == 200 and answer["usage"]["total_tokens"] > 0, answer)
        status, _, refused = call("POST", f"{a.provider}/v1/chat/completions", chat, token="tg_" + "A" * 43)
        check("simulated provider refuses a virtual key", status == 401 and refused["error"]["code"] == "virtual_key_forwarded", status)

    # leave the application as it was: the smoke test's key is revoked
    if key and key.get("id"):
        status, _, _ = call("DELETE", f"{a.gateway}/admin/v1/keys/{key['id']}", token=admin)
        check("smoke-test key revoked", status in (200, 204), status)

    print(f"\n{'all checks passed' if not failures else str(len(failures)) + ' check(s) failed'}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
