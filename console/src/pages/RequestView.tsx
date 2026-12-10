import type { ReactNode } from "react";
import { useParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, type Attempt, type GuardrailEvent, type RequestDetail } from "../api";
import { money, ms, tokens, when, day } from "../format";
import { Badge, Banner, CopyText, ErrorNote, Loading, PageHeader, Panel } from "../components/ui";
import { GuardrailBadge, OutcomeBadge } from "../components/outcome";

const REASON: Record<string, string> = {
  server_error: "Server error before the first byte",
  rate_limited: "The provider answered 429",
  timeout: "No first byte within the time limit",
  unreachable: "The provider could not be reached",
  not_configured: "The provider has no address configured",
  circuit_open: "Skipped: its circuit breaker is open",
  stream_broken: "The stream broke after the first byte",
  failed: "Failed",
};

/** S-05: one request: what happened, where the time went, which provider answered, what it cost, what the guardrails did. */
export function RequestViewPage() {
  const { id = "" } = useParams();
  const q = useQuery({ queryKey: ["request", id], queryFn: () => api<RequestDetail>(`/requests/${encodeURIComponent(id)}`), retry: (n, e) => n < 5 && (e as { status?: number }).status === 404 });
  const crumbs = [{ to: "/requests", label: "Request log" }];

  if (q.isPending) return <Loading label="Loading the request" />;
  if (q.isError) return (
    <>
      <PageHeader title={<span className="font-mono">{id}</span>} crumbs={crumbs} />
      {(q.error as { status?: number }).status === 404
        ? <Banner tone="grey" title="This request is not in the ledger">Requests appear a second or two after they finish. Check the identifier, or refresh in a moment.</Banner>
        : <ErrorNote error={q.error} retry={() => void q.refetch()} />}
    </>
  );
  const r = q.data;
  const t = r.timings;
  const blocked = r.guardrailEvents.find((e) => e.action === "blocked");

  return (
    <>
      <PageHeader crumbs={crumbs} title={<span className="font-mono">{r.id}</span>}
        subtitle={<>{r.application?.name ?? "No application"}{r.key && <> · key {r.key.name} <code className="font-mono text-[13px]">{r.key.prefix}…</code></>} · {when(r.createdAt)}</>}
        actions={<span className="rounded-md border border-slate-300 bg-white px-3 py-1.5"><CopyText value={r.id} label="Copy request id" /></span>} />
      {blocked && (
        <Banner tone="red" title={`Blocked by the ${blocked.guardrail} guardrail`}>
          The request was refused with 400 guardrail_blocked before any provider was called{blocked.score !== null && <>: score {blocked.score.toFixed(2)} against threshold {blocked.threshold?.toFixed(2)}</>}. Nothing was billed.
        </Banner>
      )}
      <div className="mb-6 grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-4">
        <Card label="Outcome" value={String(r.httpStatus)} sub={<OutcomeBadge outcome={r.outcome} fallback={r.fallbackCount > 0} />} />
        <Card label="Total latency" value={tokens(t.latencyMs)} unit="ms" sub={t.addedMs !== null ? <>Added by Tollgate: {ms(t.addedMs)}</> : null} />
        <Card label="Tokens in / out" value={`${tokens(r.inputTokens)} / ${tokens(r.outputTokens)}`} sub={r.usageEstimated ? "Estimated: the provider reported no usage" : r.provider ? "As reported by the provider" : "No provider was called"} />
        <Card label="Cost" value={money(r.costUsd, true)} unit="USD" sub={r.price ? <>Price in force: ${r.price.inputPerMTok} / ${r.price.outputPerMTok} per M</> : "Not billed"} />
      </div>

      <Panel title="Timeline" subtitle="Time spent in each stage · ms from arrival" className="mb-6"><Timeline r={r} /></Panel>

      <div className="mb-6 grid grid-cols-1 gap-6 lg:grid-cols-2">
        <Panel title="Routing" subtitle={r.modelAlias ? <>Alias <span className="font-mono">{r.modelAlias}</span></> : undefined}>
          {r.attempts?.length ? (
            <ol className="flex flex-col gap-3">
              {r.attempts.map((a, i) => <AttemptRow key={i} a={a} n={i + 1} />)}
            </ol>
          ) : <p className="text-slate-600">No provider was called: the gateway answered {r.httpStatus} itself.</p>}
        </Panel>
        <Panel title="Guardrails" subtitle={r.policy ? <>Policy <span className="font-mono">{r.policy.name}</span></> : undefined}>
          <GuardrailLines r={r} />
          <p className="mt-4 text-[12.5px] text-slate-600">Detected values are never stored or shown; only their types and counts.</p>
        </Panel>
      </div>

      <div className="grid grid-cols-1 gap-6 lg:grid-cols-2">
        <Panel title="Usage and cost">
          <dl className="grid grid-cols-1 gap-y-1 sm:grid-cols-[200px_1fr] sm:gap-y-2">
            <dt className="text-slate-600">Input tokens</dt><dd className="num">{tokens(r.inputTokens)} · {r.usageEstimated ? "estimated" : "reported"}</dd>
            <dt className="text-slate-600">Output tokens</dt><dd className="num">{tokens(r.outputTokens)} · {r.usageEstimated ? "estimated" : "reported"}</dd>
            <dt className="text-slate-600">Price in force</dt><dd>{r.price ? <><span className="font-mono">{r.price.model}</span> at {r.price.provider}, from {day(r.price.effectiveFrom)}</> : "—"}</dd>
            <dt className="text-slate-600">Cost</dt><dd className="num">{money(r.costUsd, true)}</dd>
            <dt className="text-slate-600">Budget left now</dt><dd className="num">{r.budget ? <>{money(r.budget.remainingUsd)} of {money(r.budget.limitUsd)} ({r.budget.mode})</> : "No application budget"}</dd>
          </dl>
        </Panel>
        <Panel title="Prompt" subtitle={r.excerpt ? "Redacted excerpt, at most 200 characters" : "Excerpt not stored"}>
          <dl className="grid grid-cols-1 gap-y-1 rounded-md bg-slate-50 p-4 sm:grid-cols-[120px_1fr] sm:gap-y-2">
            <dt className="text-slate-600">SHA-256</dt><dd className="font-mono text-[12.5px]">{r.promptHash ? `${r.promptHash.slice(0, 4)}…${r.promptHash.slice(-4)}` : "—"}</dd>
            <dt className="text-slate-600">Size</dt><dd className="num">{tokens(r.promptChars)} characters</dd>
            <dt className="text-slate-600">Excerpt</dt>
            <dd>{r.excerpt ? <q className="text-slate-800">{r.excerpt}</q> : r.policy ? <>Off in policy <span className="font-mono">{r.policy.name}</span></> : "Not stored"}</dd>
          </dl>
          {r.traceId && <p className="mt-3 text-[12.5px] text-slate-600">Trace <CopyText value={r.traceId} /></p>}
        </Panel>
      </div>
    </>
  );
}

function Card({ label, value, unit, sub }: { label: string; value: string; unit?: string; sub?: ReactNode }) {
  return (
    <div className="rounded-lg border border-slate-200 bg-white px-5 py-4">
      <p className="text-[13px] text-slate-600">{label}</p>
      <p className="num mt-1.5 text-[28px] font-semibold leading-none">{value}{unit && <span className="ml-1.5 text-[14px] font-normal text-slate-600">{unit}</span>}</p>
      {sub && <div className="mt-2 text-[13px] text-slate-600">{sub}</div>}
    </div>
  );
}

interface Stage { label: string; start: number; ms: number; note: string; tone: "light" | "brand" | "red" | "grey" }

function Timeline({ r }: { r: RequestDetail }) {
  const t = r.timings;
  const total = Math.max(1, t.latencyMs);
  const stages: Stage[] = [];
  const admit = t.admitMs ?? 0;
  stages.push({ label: "Authenticate and admit", start: 0, ms: admit, note: "Key, rate limits and budget reservation, from memory", tone: "light" });
  if (t.guardMs !== null) stages.push({ label: "Guard", start: admit, ms: t.guardMs, note: "Secrets, personal data, injection score", tone: "light" });
  for (const a of r.attempts ?? []) {
    if (a.result === "skipped") continue;
    stages.push({
      label: `Route · ${a.provider}`, start: a.startMs, ms: a.ms,
      note: a.result === "served" ? (t.ttfbMs !== null ? `First byte at ${tokens(t.ttfbMs)} ms` : "Served") : REASON[a.reason ?? "failed"] ?? a.reason ?? "Failed",
      tone: a.result === "served" ? "brand" : a.result === "failed" ? "red" : "grey",
    });
  }
  const end = Math.max(...stages.map((s) => s.start + s.ms));
  stages.push({ label: "Account and record", start: end, ms: Math.max(0, t.latencyMs - end), note: "Usage, cost and the ledger row; written after the response", tone: "light" });
  const colors = { light: "bg-brand-100", brand: "bg-brand", red: "bg-red-600", grey: "bg-slate-400" };
  return (
    <>
      <div className="flex flex-col gap-2.5">
        {stages.map((s, i) => (
          <div key={i} className="grid grid-cols-[minmax(0,1fr)_auto] items-center gap-x-4 gap-y-1 sm:grid-cols-[150px_1fr_70px] lg:grid-cols-[180px_1fr_80px_minmax(0,300px)] lg:gap-4">
            <span>{s.label}</span>
            <span className="relative order-1 col-span-2 h-3.5 rounded bg-slate-100 sm:order-none sm:col-span-1" aria-hidden>
              <span className={`absolute inset-y-0 rounded ${colors[s.tone]}`} style={{ left: `${(s.start / total) * 100}%`, width: `${Math.max(0.4, (s.ms / total) * 100)}%` }} />
            </span>
            <span className="num text-right">{ms(s.ms)}</span>
            <span className="order-last col-span-2 text-[13px] text-slate-600 sm:order-none sm:col-span-3 lg:col-span-1 lg:truncate" title={s.note}>{s.note}</span>
          </div>
        ))}
      </div>
      <p className="mt-4 text-[13px] text-slate-600">Added latency = total latency − time at the provider = {ms(t.addedMs)}. Gateway stages use memory only; the database is written after the response.</p>
    </>
  );
}

function AttemptRow({ a, n }: { a: Attempt; n: number }) {
  const badge = a.result === "served" ? <Badge tone="green">Served</Badge> : a.result === "skipped" ? <Badge tone="grey">Skipped</Badge> : a.result === "abandoned" ? <Badge tone="grey">Client left</Badge> : <Badge tone="red">Left</Badge>;
  return (
    <li className="flex items-center gap-3 rounded-md border border-slate-200 px-4 py-3">
      <span className="num text-slate-500">{n}</span>
      <div className="flex-1">
        <p className="font-mono text-[13px]">{a.provider} · {a.model}</p>
        <p className="text-[13px] text-slate-600">{a.result === "served" ? `${tokens(a.ms)} ms at the provider` : `${REASON[a.reason ?? "failed"] ?? a.reason}${a.providerStatus ? ` (${a.providerStatus})` : ""} · ${tokens(a.ms)} ms`}</p>
      </div>
      {badge}
    </li>
  );
}

function GuardrailLines({ r }: { r: RequestDetail }) {
  const p = r.policy;
  const by = (g: string) => r.guardrailEvents.filter((e) => e.guardrail === g);
  const lines: { name: string; about: string; mode: string; events: GuardrailEvent[]; none: string }[] = [
    { name: "Secrets", about: "Formats, private-key markers, entropy", mode: p?.secrets ?? "—", events: by("secrets"), none: "None found" },
    { name: "Personal data", about: "Patterns and the names model", mode: p?.pii ?? "—", events: by("pii"), none: "None found" },
    { name: "Injection", about: p ? `Classifier · threshold ${p.injectionThreshold.toFixed(2)}` : "Classifier", mode: p?.injection ?? "—", events: by("injection"), none: "Below threshold" },
  ];
  const reached = r.timings.guardMs !== null;
  return (
    <ul className="divide-y divide-slate-100">
      {lines.map((l) => (
        <li key={l.name} className="flex flex-wrap items-start justify-between gap-x-4 gap-y-2 py-3">
          <div className="min-w-0">
            <p className="font-medium">{l.name}</p>
            <p className="text-[13px] text-slate-600">{l.events.length ? l.events.map(describe).join("; ") : l.about}</p>
          </div>
          <div className="flex shrink-0 flex-wrap items-center gap-2">
            <Badge tone={l.mode === "shadow" ? "magenta-outline" : l.mode === "off" ? "grey" : "grey"} dot>{l.mode}</Badge>
            {l.events.length
              ? l.events.map((e) => <GuardrailBadge key={e.id} guardrail={e.guardrail} action={e.action} mode={e.mode} />)
              : <span className="w-28 text-right text-[13px]">{!reached ? "Not reached" : l.mode === "off" ? "Off" : l.none}</span>}
          </div>
        </li>
      ))}
    </ul>
  );
}

function describe(e: GuardrailEvent) {
  if (e.score !== null) return `Score ${e.score.toFixed(3)} against threshold ${e.threshold?.toFixed(2)} · ${e.mode}`;
  const entities = (e.details?.entities ?? {}) as Record<string, number>;
  const parts = Object.entries(entities).map(([k, v]) => `${k} ×${v} → <${k}_n>`);
  if (e.action === "error") return `Could not run (${String(e.details?.reason ?? "error")})`;
  return parts.length ? `${parts.join(", ")}${e.guardrail === "pii" && e.action === "replaced" ? ", restored in the answer" : ""}` : e.action;
}
