"""Smoke test of the official OpenAI SDK for Python against Tollgate (NFR-12, US-01).

The SDK is configured by its own environment variables only, OPENAI_BASE_URL and OPENAI_API_KEY, as an existing application
would be. TOLLGATE_MODEL is the model alias (default chat-default). Exit code 0 when every check passes.
"""
import os
import sys

import openai
from openai import OpenAI

MODEL = os.environ.get("TOLLGATE_MODEL", "chat-default")
MESSAGES = [{"role": "system", "content": "Be brief."}, {"role": "user", "content": "Say hello."}]


def main():
    client = OpenAI()  # base URL and key from the environment: nothing Tollgate-specific
    failures = []

    def check(name, ok, detail=""):
        print(f"{'ok  ' if ok else 'FAIL'} python {name}{'' if ok else ' - ' + str(detail)}")
        if not ok:
            failures.append(name)

    raw = client.chat.completions.with_raw_response.create(model=MODEL, messages=MESSAGES)
    completion = raw.parse()
    check("non-streaming completion", bool(completion.choices[0].message.content) and completion.usage.total_tokens > 0, completion)
    check("request id header", raw.headers.get("x-tollgate-request-id", "").startswith("req_"), raw.headers)

    text, finish, usage_seen = "", None, False
    for chunk in client.chat.completions.create(model=MODEL, messages=MESSAGES, stream=True):
        usage_seen = usage_seen or chunk.usage is not None
        if chunk.choices:
            text += chunk.choices[0].delta.content or ""
            finish = chunk.choices[0].finish_reason or finish
    check("streaming completion", bool(text) and finish == "stop", (text, finish))
    check("no usage chunk unless asked", not usage_seen)

    usage = None
    for chunk in client.chat.completions.create(model=MODEL, messages=MESSAGES, stream=True, stream_options={"include_usage": True}):
        usage = chunk.usage or usage
    check("usage chunk when asked", usage is not None and usage.total_tokens > 0, usage)

    ids = [m.id for m in client.models.list()]
    check("model list", MODEL in ids, ids)

    try:
        client.chat.completions.create(model="not-an-allowed-alias", messages=MESSAGES)
        check("error contract", False, "no error raised")
    except openai.PermissionDeniedError as e:
        check("error contract", e.status_code == 403 and e.code == "model_not_allowed", e)

    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
