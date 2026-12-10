// Smoke test of the official OpenAI SDK for JavaScript against Tollgate (NFR-12, US-01).
// The SDK is configured by its own environment variables only, OPENAI_BASE_URL and OPENAI_API_KEY.
// TOLLGATE_MODEL is the model alias (default chat-default). Exit code 0 when every check passes.
import OpenAI from "openai";

const model = process.env.TOLLGATE_MODEL ?? "chat-default";
const messages = [
  { role: "system", content: "Be brief." },
  { role: "user", content: "Say hello." },
];
const client = new OpenAI(); // base URL and key from the environment: nothing Tollgate-specific
const failures = [];

function check(name, ok, detail = "") {
  console.log(`${ok ? "ok  " : "FAIL"} javascript ${name}${ok ? "" : " - " + JSON.stringify(detail)}`);
  if (!ok) failures.push(name);
}

const { data: completion, response } = await client.chat.completions.create({ model, messages }).withResponse();
check("non-streaming completion", Boolean(completion.choices[0].message.content) && completion.usage.total_tokens > 0, completion);
check("request id header", (response.headers.get("x-tollgate-request-id") ?? "").startsWith("req_"));

let text = "";
let finish = null;
let usageSeen = false;
for await (const chunk of await client.chat.completions.create({ model, messages, stream: true })) {
  usageSeen ||= chunk.usage != null;
  if (chunk.choices.length > 0) {
    text += chunk.choices[0].delta.content ?? "";
    finish = chunk.choices[0].finish_reason ?? finish;
  }
}
check("streaming completion", text.length > 0 && finish === "stop", { text, finish });
check("no usage chunk unless asked", !usageSeen);

let usage = null;
for await (const chunk of await client.chat.completions.create({ model, messages, stream: true, stream_options: { include_usage: true } })) {
  usage = chunk.usage ?? usage;
}
check("usage chunk when asked", usage != null && usage.total_tokens > 0, usage);

const ids = [];
for await (const m of client.models.list()) ids.push(m.id);
check("model list", ids.includes(model), ids);

try {
  await client.chat.completions.create({ model: "not-an-allowed-alias", messages });
  check("error contract", false, "no error raised");
} catch (e) {
  check("error contract", e instanceof OpenAI.PermissionDeniedError && e.status === 403 && e.code === "model_not_allowed", String(e));
}

process.exit(failures.length ? 1 : 0);
