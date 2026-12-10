import { Link, useSearchParams } from "react-router";
import { keepPreviousData, useQueries, useQuery } from "@tanstack/react-query";
import { api, qs, type ApplicationView, type GuardrailEvent, type Paged } from "../api";
import { count, month, stamp } from "../format";
import { Banner, Button, Empty, ErrorNote, Loading, PageHeader, Pager, Stat, Table, Td, inputClass } from "../components/ui";
import { GuardrailBadge } from "../components/outcome";

const monthStart = () => { const d = new Date(); return new Date(Date.UTC(d.getUTCFullYear(), d.getUTCMonth(), 1)).toISOString(); };

const CARDS = [
  { key: "pii-replaced", label: "Personal data replaced", guardrail: "pii", action: "replaced", sub: "requests with values swapped for placeholders" },
  { key: "secrets-replaced", label: "Secrets replaced", guardrail: "secrets", action: "replaced", sub: "credentials removed before the provider" },
  { key: "blocked", label: "Blocked", guardrail: "", action: "blocked", sub: "refused with 400 guardrail_blocked" },
  { key: "flagged", label: "Shadow flags", guardrail: "", action: "flagged", sub: "recorded only; the request went through" },
  { key: "error", label: "Guardrail failures", guardrail: "", action: "error", sub: "a model or pattern stage could not run" },
] as const;

/** S-06: replacements, flags, blocks and failures, with what each was and never the value. */
export function GuardrailsPage() {
  const [params, setParams] = useSearchParams();
  const get = (k: string) => params.get(k) ?? "";
  const from = monthStart();
  const filter = { guardrail: get("guardrail"), action: get("action"), applicationId: get("applicationId"), page: Number(get("page") || 1), pageSize: 50 };
  const counts = useQueries({
    queries: CARDS.map((c) => ({
      queryKey: ["guardrail-count", c.key, from],
      queryFn: () => api<Paged<GuardrailEvent>>(`/guardrail-events${qs({ guardrail: c.guardrail, action: c.action, from, pageSize: 1 })}`),
      refetchInterval: 15_000,
    })),
  });
  const list = useQuery({ queryKey: ["guardrail-events", filter], queryFn: () => api<Paged<GuardrailEvent>>(`/guardrail-events${qs(filter)}`), placeholderData: keepPreviousData, refetchInterval: 10_000 });
  const apps = useQuery({ queryKey: ["applications", "all"], queryFn: () => api<Paged<ApplicationView>>("/applications?pageSize=100") });
  const set = (k: string, v: string) => { const p = new URLSearchParams(params); if (v) p.set(k, v); else p.delete(k); p.delete("page"); setParams(p); };
  const errors = counts[4]?.data?.total ?? 0;
  const period = `${month(from)} to date`;

  return (
    <>
      <PageHeader title="Guardrail events" subtitle={`What the guardrails replaced, flagged, blocked or failed to check · ${period}`}
        actions={<Link to="/policies" className="inline-flex h-9 items-center rounded-md border border-slate-300 bg-white px-3.5 font-medium hover:bg-slate-50">Policies</Link>} />
      {errors > 0 && (
        <Banner tone="amber" title={`${count(errors)} guardrail ${errors === 1 ? "failure" : "failures"} this month`}
          action={<Button onClick={() => set("action", "error")}>Show failures</Button>}>
          A stage that cannot run follows its policy: closed refuses the request with 503, open lets it through and records the failure here.
        </Banner>
      )}
      <div className="mb-6 grid grid-cols-2 gap-4 sm:grid-cols-3 lg:grid-cols-5">
        {CARDS.map((c, i) => (
          <button key={c.key} type="button" className="text-left" onClick={() => setParams({ ...(c.guardrail ? { guardrail: c.guardrail } : {}), action: c.action })}>
            <Stat label={c.label} value={counts[i]?.data ? count(counts[i]!.data!.total) : "…"} sub={<>{c.sub}{c.key === "flagged" && <span className="mt-1 block text-model">Magenta: decided by a model</span>}</>} />
          </button>
        ))}
      </div>
      <div className="mb-4 flex flex-wrap gap-2">
        <select aria-label="Guardrail" className={`${inputClass} w-[calc(50%-4px)] sm:w-44`} value={get("guardrail")} onChange={(e) => set("guardrail", e.target.value)}>
          <option value="">All guardrails</option><option value="secrets">Secrets</option><option value="pii">Personal data</option><option value="injection">Injection</option>
        </select>
        <select aria-label="Action" className={`${inputClass} w-[calc(50%-4px)] sm:w-40`} value={get("action")} onChange={(e) => set("action", e.target.value)}>
          <option value="">All actions</option><option value="replaced">Replaced</option><option value="flagged">Flagged (shadow)</option><option value="blocked">Blocked</option><option value="error">Failed</option>
        </select>
        <select aria-label="Application" className={`${inputClass} w-full sm:w-52`} value={get("applicationId")} onChange={(e) => set("applicationId", e.target.value)}>
          <option value="">All applications</option>
          {apps.data?.items.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
        </select>
        {(get("guardrail") || get("action") || get("applicationId")) && <Button onClick={() => setParams({})}>Clear filters</Button>}
      </div>
      {list.isPending ? <Loading /> : list.isError ? <ErrorNote error={list.error} retry={() => void list.refetch()} /> : list.data.total === 0 ? <Empty title="No events match">Nothing was replaced, flagged, blocked or failed for these filters.</Empty> : (
        <>
          <Table head={["Time (UTC)", "Request", "Application", "Event", "Mode", "Score / threshold", "What was found"]} caption="Guardrail events">
            {list.data.items.map((e) => (
              <tr key={e.id}>
                <Td className="num whitespace-nowrap text-slate-700">{stamp(e.createdAt)}</Td>
                <Td className="whitespace-nowrap"><Link to={`/requests/${e.requestId}`} className="font-mono text-[12.5px] text-brand hover:underline">{e.requestId.slice(0, 16)}…</Link></Td>
                <Td className="whitespace-nowrap font-mono text-[12.5px]">{e.application ?? "—"}</Td>
                <Td><GuardrailBadge guardrail={e.guardrail} action={e.action} mode={e.mode} /></Td>
                <Td>{e.mode}</Td>
                <Td className="num whitespace-nowrap">{e.score !== null ? <span className={e.guardrail === "injection" ? "text-model" : ""}>{e.score.toFixed(3)} / {e.threshold?.toFixed(2)}</span> : "—"}</Td>
                <Td className="text-slate-700">{found(e)}</Td>
              </tr>
            ))}
          </Table>
          <Pager page={list.data.page} pageSize={list.data.pageSize} total={list.data.total} onPage={(p) => { const n = new URLSearchParams(params); n.set("page", String(p)); setParams(n); }} />
        </>
      )}
      <p className="mt-4 text-[12.5px] text-slate-600">Values are never stored: an event holds the entity types and counts, or the classifier score.</p>
    </>
  );
}

function found(e: GuardrailEvent) {
  const d = e.details ?? {};
  if (e.action === "error") return `Could not run: ${String(d.reason ?? "error")}${d.stage ? ` (${String(d.stage)})` : ""}`;
  const entities = d.entities as Record<string, number> | undefined;
  const kinds = d.kinds as Record<string, number> | undefined;
  if (entities) return Object.entries(kinds ?? entities).map(([k, v]) => `${k} ×${v}`).join(", ");
  return e.guardrail === "injection" ? "Prompt scored as an injection attempt" : "—";
}
