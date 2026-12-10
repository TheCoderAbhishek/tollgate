import { useEffect, useMemo, useState, type ReactNode } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { useMutation, useQueries, useQuery, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, qs, type ApplicationView, type GuardrailEvent, type GuardrailMode, type Paged, type PolicyItem } from "../api";
import { count, when } from "../format";
import { useSession } from "../session";
import { Badge, Banner, Button, CopyText, Dialog, ErrorNote, Loading, PageHeader, Panel, fieldClass, useToast } from "../components/ui";

const MODES: GuardrailMode[] = ["off", "shadow", "enforce"];
const ENTITIES: [string, string][] = [["EMAIL", "Email"], ["PHONE", "Phone"], ["IBAN", "IBAN"], ["CARD", "Card"], ["IP", "IP address"], ["PERSON", "Names (model)"]];
const ALIASES = ["chat-default", "chat-large", "chat-reasoning"];
/** The ranges the admin API accepts, checked here so a wrong value is shown at its field rather than after saving. */
const LIMIT_RANGE = { requestsPerMinute: 100_000, tokensPerMinute: 100_000_000, maxConcurrent: 1_000, maxOutputTokens: 1_000_000 } as const;
const FIELD_LABEL: Record<string, string> = {
  "limits.requestsPerMinute": "Requests per minute", "limits.tokensPerMinute": "Tokens per minute", "limits.maxConcurrent": "Concurrent requests",
  "limits.maxOutputTokens": "Output tokens per request", allowedModels: "Allowed model aliases",
};

type Draft = Pick<PolicyItem, "description" | "allowedModels" | "limits" | "guardrails" | "logging">;
const draftOf = (p: PolicyItem): Draft => structuredClone({ description: p.description, allowedModels: p.allowedModels, limits: p.limits, guardrails: p.guardrails, logging: p.logging });

/** S-07: policies. An edit shows what will change before it is saved; blocking rules should start in shadow. */
export function PoliciesPage() {
  const { id } = useParams();
  const navigate = useNavigate();
  const policies = useQuery({ queryKey: ["policies"], queryFn: () => api<PolicyItem[] | Paged<PolicyItem>>("/policies").then((r) => (Array.isArray(r) ? r : r.items)) });

  useEffect(() => {
    if (!id && policies.data?.length) navigate(`/policies/${policies.data[0]!.id}`, { replace: true });
  }, [id, policies.data, navigate]);

  if (policies.isPending) return <Loading />;
  if (policies.isError) return <><PageHeader title="Policies" /><ErrorNote error={policies.error} retry={() => void policies.refetch()} /></>;
  const selected = policies.data.find((p) => p.id === id);

  return (
    <>
      <PageHeader title="Policies" subtitle="Limits, allowed models and guardrails, shared by the applications that use each policy" />
      <div className="grid grid-cols-1 gap-6 lg:grid-cols-[260px_minmax(0,1fr)]">
        <nav aria-label="Policies" className="-mx-1 flex gap-2 overflow-x-auto px-1 pb-1 lg:mx-0 lg:flex-col lg:gap-1 lg:overflow-visible lg:px-0 lg:pb-0">
          {policies.data.map((p) => (
            <Link key={p.id} to={`/policies/${p.id}`} aria-current={p.id === id ? "page" : undefined}
              className={`shrink-0 rounded-lg border px-3 py-2.5 lg:shrink ${p.id === id ? "border-brand bg-brand-50" : "border-slate-200 bg-white hover:border-slate-300"}`}>
              <span className="block font-mono text-[13px] font-medium">{p.name}</span>
              <span className="mt-1 flex items-center gap-2 text-[12.5px] text-slate-600">
                {p.applications.length} {p.applications.length === 1 ? "application" : "applications"} · v{p.version}
                <Badge tone={p.guardrails.injection.mode === "enforce" ? "magenta" : p.guardrails.injection.mode === "shadow" ? "magenta-outline" : "grey"}>injection {p.guardrails.injection.mode}</Badge>
              </span>
            </Link>
          ))}
        </nav>
        {selected ? <Editor key={`${selected.id}:${selected.version}`} policy={selected} /> : <Loading />}
      </div>
    </>
  );
}

interface Change { field: string; before: string; after: string; blocking?: boolean; limits?: boolean }

function changesOf(p: PolicyItem, d: Draft): Change[] {
  const out: Change[] = [];
  const add = (field: string, before: unknown, after: unknown, extra: Partial<Change> = {}) => {
    const b = fmt(before), a = fmt(after);
    if (b !== a) out.push({ field, before: b, after: a, ...extra });
  };
  const g = p.guardrails, n = d.guardrails;
  add("Secrets mode", g.secrets.mode, n.secrets.mode, { blocking: n.secrets.mode === "enforce" && n.secrets.action === "block" });
  add("Secrets action", g.secrets.action, n.secrets.action, { blocking: n.secrets.action === "block" && n.secrets.mode === "enforce" });
  add("Secrets on failure", g.secrets.onError, n.secrets.onError);
  add("Personal data mode", g.pii.mode, n.pii.mode);
  add("Personal data types", g.pii.entities, n.pii.entities);
  add("Personal data on failure", g.pii.onError, n.pii.onError);
  add("Injection mode", g.injection.mode, n.injection.mode, { blocking: n.injection.mode === "enforce" });
  add("Injection threshold", g.injection.threshold.toFixed(2), n.injection.threshold.toFixed(2), { blocking: n.injection.mode === "enforce" && n.injection.threshold < g.injection.threshold });
  add("Injection on failure", g.injection.onError, n.injection.onError);
  add("Store redacted excerpts", p.logging.storeExcerpt ? "yes" : "no", d.logging.storeExcerpt ? "yes" : "no");
  add("Description", p.description ?? "", d.description ?? "");
  add("Requests per minute", p.limits.requestsPerMinute, d.limits.requestsPerMinute, { limits: true });
  add("Tokens per minute", p.limits.tokensPerMinute, d.limits.tokensPerMinute, { limits: true });
  add("Concurrent requests", p.limits.maxConcurrent, d.limits.maxConcurrent, { limits: true });
  add("Output tokens per request", p.limits.maxOutputTokens, d.limits.maxOutputTokens, { limits: true });
  add("Allowed models", p.allowedModels, d.allowedModels, { limits: true });
  return out;
}
const fmt = (v: unknown) => (Array.isArray(v) ? [...v].sort().join(", ") || "none" : String(v ?? ""));

function Editor({ policy }: { policy: PolicyItem }) {
  const { can } = useSession();
  const toast = useToast();
  const queries = useQueryClient();
  const [draft, setDraft] = useState<Draft>(() => draftOf(policy));
  const [reviewing, setReviewing] = useState(false);
  const changes = useMemo(() => changesOf(policy, draft), [policy, draft]);
  const limitsEditable = can("manageLimits");
  const limitErrors = Object.fromEntries((Object.keys(LIMIT_RANGE) as (keyof typeof LIMIT_RANGE)[])
    .filter((k) => !Number.isInteger(draft.limits[k]) || draft.limits[k] < 1 || draft.limits[k] > LIMIT_RANGE[k])
    .map((k) => [k, `A whole number from 1 to ${LIMIT_RANGE[k].toLocaleString("en-US")}.`])) as Partial<Record<keyof typeof LIMIT_RANGE, string>>;
  const modelsError = draft.allowedModels.length === 0 ? "Allow at least one model alias." : undefined;
  const invalid = Object.keys(limitErrors).length > 0 || !!modelsError;
  const set = (f: (d: Draft) => void) => setDraft((d) => { const n = structuredClone(d); f(n); return n; });

  const save = useMutation({
    mutationFn: () => {
      const body: Record<string, unknown> = { version: policy.version };
      const changed = new Set(changes.map((c) => c.field));
      if ([...changed].some((f) => f.startsWith("Secrets") || f.startsWith("Personal") || f.startsWith("Injection"))) body.guardrails = draft.guardrails;
      if (changed.has("Store redacted excerpts")) body.logging = draft.logging;
      if (changed.has("Description")) body.description = draft.description?.trim() || null;
      if (changes.some((c) => c.limits && c.field !== "Allowed models")) body.limits = draft.limits;
      if (changed.has("Allowed models")) body.allowedModels = draft.allowedModels;
      return api<PolicyItem>(`/policies/${policy.id}`, { method: "PUT", json: body });
    },
    onSuccess: (saved) => {
      setReviewing(false);
      toast({
        tone: "green", title: `Policy ${saved.name} saved · version ${saved.version}`,
        body: <>In force from {when(saved.updatedAt)}, for the next request of its {saved.applications.length} applications. <Link className="text-brand underline" to={`/audit?targetId=${saved.id}&action=policy.updated`}>View the audit event</Link></>,
      });
      void queries.invalidateQueries({ queryKey: ["policies"] });
    },
  });
  const err = save.error instanceof ApiError ? save.error : null;

  return (
    <div>
      <div className="mb-4 flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <h2 className="font-mono text-[18px] font-semibold">{policy.name}</h2>
          <p className="text-[13px] text-slate-600">Version {policy.version} · changed {when(policy.updatedAt)} · used by {policy.applications.length ? policy.applications.join(", ") : "no application"}</p>
        </div>
        <div className="flex gap-2">
          <Button disabled={!changes.length} onClick={() => { setDraft(draftOf(policy)); save.reset(); }}>Discard</Button>
          <Button variant="primary" disabled={!changes.length || invalid} title={invalid ? "Correct the limits and models first" : undefined} onClick={() => { save.reset(); setReviewing(true); }}>Review {changes.length || ""} {changes.length === 1 ? "change" : "changes"}</Button>
        </div>
      </div>

      <div className="flex flex-col gap-5">
        <Panel title="Secrets" subtitle="API keys, tokens and private keys, by format and entropy">
          <Row label="Mode"><ModePicker name="Secrets mode" value={draft.guardrails.secrets.mode} onChange={(m) => set((d) => { d.guardrails.secrets.mode = m; })} /></Row>
          <Row label="When found"><Segmented name="Secrets action" options={[["replace", "Replace with a placeholder"], ["block", "Block the request"]]} value={draft.guardrails.secrets.action} onChange={(v) => set((d) => { d.guardrails.secrets.action = v as "replace" | "block"; })} /></Row>
          <Row label="If it cannot run"><FailurePicker name="Secrets on failure" value={draft.guardrails.secrets.onError} onChange={(v) => set((d) => { d.guardrails.secrets.onError = v; })} /></Row>
        </Panel>
        <Panel title="Personal data" subtitle="Replaced with placeholders before the provider, restored in the answer">
          <Row label="Mode"><ModePicker name="Personal data mode" value={draft.guardrails.pii.mode} onChange={(m) => set((d) => { d.guardrails.pii.mode = m; })} /></Row>
          <Row label="Types">
            <fieldset className="flex flex-wrap gap-x-5 gap-y-2"><legend className="sr-only">Personal data types</legend>
              {ENTITIES.map(([k, label]) => (
                <label key={k} className={`inline-flex items-center gap-2 ${k === "PERSON" ? "text-model" : ""}`}>
                  <input type="checkbox" checked={draft.guardrails.pii.entities.includes(k)} className="h-4 w-4 accent-[#4338ca]"
                    onChange={(e) => set((d) => { d.guardrails.pii.entities = e.target.checked ? [...d.guardrails.pii.entities, k] : d.guardrails.pii.entities.filter((x) => x !== k); })} />
                  {label}
                </label>
              ))}
            </fieldset>
          </Row>
          <Row label="If it cannot run"><FailurePicker name="Personal data on failure" value={draft.guardrails.pii.onError} onChange={(v) => set((d) => { d.guardrails.pii.onError = v; })} /></Row>
        </Panel>
        <Panel title={<span className="text-model">Prompt injection</span>} subtitle="A classifier scores each prompt from 0 to 1; model-based, so shown in magenta">
          <Row label="Mode"><ModePicker name="Injection mode" value={draft.guardrails.injection.mode} onChange={(m) => set((d) => { d.guardrails.injection.mode = m; })} /></Row>
          <Row label="Threshold">
            <span className="flex flex-wrap items-center gap-x-3 gap-y-1">
              <input type="range" min={0.5} max={0.99} step={0.01} aria-label="Injection threshold" value={draft.guardrails.injection.threshold}
                onChange={(e) => set((d) => { d.guardrails.injection.threshold = Number(e.target.value); })} className="w-full max-w-56 accent-[#a21caf] sm:w-56" />
              <span className="num w-10 font-medium">{draft.guardrails.injection.threshold.toFixed(2)}</span>
              <span className="text-[12.5px] text-slate-600">At 0.80 the benchmark shows 1.0% false positives and 99% of direct attacks caught.</span>
            </span>
          </Row>
          <Row label="If it cannot run"><FailurePicker name="Injection on failure" value={draft.guardrails.injection.onError} onChange={(v) => set((d) => { d.guardrails.injection.onError = v; })} /></Row>
        </Panel>
        <Panel title="Logging">
          <label className="inline-flex items-center gap-2">
            <input type="checkbox" className="h-4 w-4 accent-[#4338ca]" checked={draft.logging.storeExcerpt} onChange={(e) => set((d) => { d.logging.storeExcerpt = e.target.checked; })} />
            Store a redacted excerpt of each prompt (at most 200 characters, after replacement)
          </label>
          <p className="mt-1 text-[12.5px] text-slate-600">Off by default. The prompt hash and size are always kept.</p>
        </Panel>
        <Panel title="Limits and models" subtitle={limitsEditable ? "Per key" : "Per key · administrators change these"}>
          <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-4">
            {([["requestsPerMinute", "Requests per minute"], ["tokensPerMinute", "Tokens per minute"], ["maxConcurrent", "Concurrent requests"], ["maxOutputTokens", "Output tokens per request"]] as const).map(([k, label]) => (
              <label key={k} className="text-[13px] font-medium text-slate-800">{label}
                <input type="number" min={1} max={LIMIT_RANGE[k]} step={1} disabled={!limitsEditable} aria-invalid={!!limitErrors[k] || undefined}
                  className={`${fieldClass} num mt-1 disabled:bg-slate-100 ${limitErrors[k] ? "border-red-600" : ""}`} value={Number.isNaN(draft.limits[k]) ? "" : draft.limits[k]}
                  onChange={(e) => set((d) => { d.limits[k] = e.target.value === "" ? Number.NaN : Number(e.target.value); })} />
                {limitErrors[k] && <span role="alert" className="mt-1 block text-[12.5px] font-normal text-red-700">{limitErrors[k]}</span>}
              </label>
            ))}
          </div>
          <fieldset className="mt-4 flex flex-wrap gap-5" disabled={!limitsEditable}><legend className="mb-1 text-[13px] font-medium">Allowed model aliases</legend>
            {ALIASES.map((a) => (
              <label key={a} className="inline-flex items-center gap-2 font-mono text-[13px]">
                <input type="checkbox" className="h-4 w-4 accent-[#4338ca]" checked={draft.allowedModels.includes(a)}
                  onChange={(e) => set((d) => { d.allowedModels = e.target.checked ? [...d.allowedModels, a] : d.allowedModels.filter((x) => x !== a); })} />{a}
              </label>
            ))}
            {modelsError && <p role="alert" className="w-full text-[12.5px] text-red-700">{modelsError}</p>}
          </fieldset>
        </Panel>
      </div>

      <ReviewDialog open={reviewing} policy={policy} changes={changes} onClose={() => setReviewing(false)} onSave={() => save.mutate()} saving={save.isPending}
        error={err && <Banner tone="red" title={err.status === 409 ? "Someone else changed this policy" : "The policy was not saved"}>
          {err.status === 409 ? <p>Reload the policy to see their change, then make yours again.</p> : !Object.keys(err.fields).length && <p>{err.message}</p>}
          {Object.entries(err.fields).map(([k, v]) => <p key={k} className="text-[13px]">{FIELD_LABEL[k] ?? k}: {v.join(" ")}</p>)}
          {err.requestId && <p className="mt-1 text-[13px]">Request id <CopyText value={err.requestId} /></p>}
          {err.status === 409 && <Button className="mt-2" onClick={() => { setReviewing(false); void queries.invalidateQueries({ queryKey: ["policies"] }); }}>Reload policy</Button>}
        </Banner>} />
    </div>
  );
}

function ReviewDialog({ open, policy, changes, onClose, onSave, saving, error }: {
  open: boolean; policy: PolicyItem; changes: Change[]; onClose: () => void; onSave: () => void; saving: boolean; error: ReactNode;
}) {
  const blocking = changes.some((c) => c.blocking);
  const apps = useQuery({ queryKey: ["applications", "all"], queryFn: () => api<Paged<ApplicationView>>("/applications?pageSize=100"), enabled: open });
  const ids = (apps.data?.items ?? []).filter((a) => a.policy.id === policy.id).map((a) => a.id);
  const since = useMemo(() => new Date(Date.now() - 30 * 86_400_000).toISOString().slice(0, 13) + ":00:00Z", []);
  const flags = useQueries({
    queries: ids.map((applicationId) => ({
      queryKey: ["flags", applicationId, since],
      queryFn: () => api<Paged<GuardrailEvent>>(`/guardrail-events${qs({ applicationId, guardrail: "injection", action: "flagged", from: since, pageSize: 1 })}`),
      enabled: open && blocking,
    })),
  });
  const flagged = flags.reduce((n, q) => n + (q.data?.total ?? 0), 0);
  return (
    <Dialog open={open} wide title={`Review changes to ${policy.name}`} onClose={onClose}
      footer={<><Button onClick={onClose}>Keep editing</Button><Button variant={blocking ? "danger" : "primary"} busy={saving} onClick={onSave}>Save {changes.length} {changes.length === 1 ? "change" : "changes"}</Button></>}>
      {error}
      <table className="mb-4 w-full text-[13px]">
        <thead><tr className="text-left text-slate-600"><th className="py-1.5 font-medium">Setting</th><th className="py-1.5 font-medium">Now</th><th className="py-1.5 font-medium">After saving</th></tr></thead>
        <tbody className="divide-y divide-slate-100">
          {changes.map((c) => (
            <tr key={c.field}><td className="py-2 font-medium">{c.field}</td><td className="py-2 text-slate-600 line-through decoration-slate-400">{c.before || "empty"}</td><td className={`py-2 font-medium ${c.blocking ? "text-red-700" : ""}`}>{c.after || "empty"}</td></tr>
          ))}
        </tbody>
      </table>
      <p className="mb-3 text-[13px]">Applies to the next request of {policy.applications.length ? <b className="font-mono">{policy.applications.join(", ")}</b> : "no application"} (within 5 seconds).</p>
      {blocking && (
        <Banner tone="amber" title="This change blocks requests">
          Blocking rules should run in shadow first. In the last 30 days the injection classifier flagged {flags.some((q) => q.isPending) ? "…" : <b>{count(flagged)}</b>} requests of these applications in shadow mode; with enforce they would have been refused with 400.
        </Banner>
      )}
      <p className="text-[12.5px] text-slate-600">The change is recorded in the audit log with its before and after values.</p>
    </Dialog>
  );
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return <div className="grid grid-cols-1 items-center gap-1.5 py-2 sm:grid-cols-[150px_1fr] sm:gap-4"><span className="text-[13px] font-medium text-slate-700">{label}</span><div>{children}</div></div>;
}

function Segmented<T extends string>({ name, options, value, onChange }: { name: string; options: [T, string][]; value: T; onChange: (v: T) => void }) {
  return (
    <div role="radiogroup" aria-label={name} className="inline-flex overflow-hidden rounded-md border border-slate-300">
      {options.map(([v, label]) => (
        <label key={v} className={`cursor-pointer px-3 py-1.5 text-[13px] has-[:focus-visible]:outline-2 has-[:focus-visible]:outline-brand ${value === v ? "bg-brand text-white" : "bg-white text-slate-800 hover:bg-slate-50"}`}>
          <input type="radio" name={name} value={v} checked={value === v} onChange={() => onChange(v)} className="sr-only" />{label}
        </label>
      ))}
    </div>
  );
}
const ModePicker = ({ name, value, onChange }: { name: string; value: GuardrailMode; onChange: (m: GuardrailMode) => void }) =>
  <Segmented name={name} options={MODES.map((m) => [m, m === "off" ? "Off" : m === "shadow" ? "Shadow (record only)" : "Enforce"] as [GuardrailMode, string])} value={value} onChange={onChange} />;
const FailurePicker = ({ name, value, onChange }: { name: string; value: "closed" | "open"; onChange: (v: "closed" | "open") => void }) =>
  <Segmented name={name} options={[["closed", "Refuse the request (closed)"], ["open", "Let it through (open)"]]} value={value} onChange={onChange} />;
