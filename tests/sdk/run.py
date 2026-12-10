"""Runs the smoke tests of the official OpenAI SDKs for .NET, Python and JavaScript against a running gateway (NFR-12).

Usage: python tests/sdk/run.py [--gateway http://localhost:8090] [--only python,javascript,dotnet] [--python PATH]

It signs in to the admin API as the demonstration administrator, creates a virtual key for a seeded application, runs each
SDK script with only OPENAI_BASE_URL and OPENAI_API_KEY set, and revokes the key at the end. The key is never printed.
Prerequisites: pip install -r tests/sdk/python/requirements.txt, npm ci in tests/sdk/js, and the .NET 10 SDK.
"""
import argparse
import json
import os
import subprocess
import sys
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))


def call(method, url, body=None, token=None):
    req = urllib.request.Request(url, data=json.dumps(body).encode() if body is not None else None, method=method)
    req.add_header("Content-Type", "application/json")
    if token:
        req.add_header("Authorization", f"Bearer {token}")
    with urllib.request.urlopen(req, timeout=30) as r:
        raw = r.read()
        return json.loads(raw) if raw else None


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--gateway", default="http://localhost:8090")
    p.add_argument("--application", default="payments-reconciler", help="seeded application whose policy allows chat-default")
    p.add_argument("--only", default="dotnet,python,javascript")
    p.add_argument("--python", default=sys.executable, help="interpreter that has the openai package")
    a = p.parse_args()

    admin = call("POST", f"{a.gateway}/admin/v1/auth/demo", {"role": "administrator"})["accessToken"]
    apps = call("GET", f"{a.gateway}/admin/v1/applications?pageSize=100", token=admin)["items"]
    app = next(x for x in apps if x["name"] == a.application)
    key = call("POST", f"{a.gateway}/admin/v1/applications/{app['id']}/keys", {"name": "sdk-smoke"}, token=admin)

    env = {**os.environ, "OPENAI_BASE_URL": f"{a.gateway}/v1", "OPENAI_API_KEY": key["secret"], "TOLLGATE_MODEL": "chat-default"}
    commands = {
        "dotnet": ["dotnet", "run", os.path.join(HERE, "dotnet", "smoke.cs")],
        "python": [a.python, "-I", os.path.join(HERE, "python", "smoke.py")],
        "javascript": ["node", os.path.join(HERE, "js", "smoke.mjs")],
    }
    failed = []
    try:
        for name in a.only.split(","):
            print(f"--- {name}", flush=True)
            if subprocess.run(commands[name], env=env, cwd=HERE).returncode != 0:
                failed.append(name)
    finally:
        call("DELETE", f"{a.gateway}/admin/v1/keys/{key['id']}", token=admin)

    print(f"\n{'all SDKs passed' if not failed else 'failed: ' + ', '.join(failed)}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
