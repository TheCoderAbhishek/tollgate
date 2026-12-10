import { OUTCOME_LABEL } from "../format";
import { Badge, type Tone } from "./ui";

const TONE: Record<string, Tone> = {
  completed: "green", blocked: "red", budget_exceeded: "red", rate_limited: "amber", invalid_key: "grey", model_not_allowed: "grey",
  request_too_large: "grey", guardrail_unavailable: "amber", provider_unavailable: "red", provider_error: "red", client_disconnected: "grey",
  invalid_request: "grey", gateway_error: "red",
};

export function OutcomeBadge({ outcome, fallback }: { outcome: string; fallback?: boolean }) {
  return <Badge tone={TONE[outcome] ?? "grey"}>{OUTCOME_LABEL[outcome] ?? outcome}{fallback ? " · fallback" : ""}</Badge>;
}

/** A guardrail action. Anything decided by a model-based guardrail (the injection classifier, names) is magenta. */
export function GuardrailBadge({ guardrail, action, mode }: { guardrail: string; action: string; mode?: string }) {
  const model = guardrail === "injection";
  const label = `${guardrail === "pii" ? "personal data" : guardrail} ${action}`;
  if (mode === "shadow" || action === "flagged") return <Badge tone="magenta-outline" title="Shadow mode: recorded, not enforced">{label} · shadow</Badge>;
  if (action === "blocked") return <Badge tone={model ? "magenta" : "red"}>{label}</Badge>;
  if (action === "error") return <Badge tone="amber">{label}</Badge>;
  return <Badge tone={model ? "magenta" : "indigo"}>{label}</Badge>;
}
