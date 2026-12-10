import { useState } from "react";
import { Link, useNavigate, useSearchParams } from "react-router";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { api, qs, type ApplicationView, type Paged, type RequestItem } from "../api";
import { OUTCOME_LABEL, money, ms, stamp, tokens } from "../format";
import { Button, Empty, ErrorNote, Loading, PageHeader, Pager, Table, Td, inputClass } from "../components/ui";
import { GuardrailBadge, OutcomeBadge } from "../components/outcome";

const RANGES: Record<string, { label: string; hours: number | null }> = {
  "1h": { label: "Last hour", hours: 1 },
  "24h": { label: "Last 24 hours", hours: 24 },
  "7d": { label: "Last 7 days", hours: 168 },
  all: { label: "All time", hours: null },
};

/** S-04: every request through the gateway, newest first. Filters live in the address, so a view can be shared. */
export function RequestLogPage() {
  const [params, setParams] = useSearchParams();
  const navigate = useNavigate();
  const get = (k: string) => params.get(k) ?? "";
  const range = get("range") || "7d";
  const page = Number(get("page") || 1);
  const hours = RANGES[range]?.hours ?? null;
  const from = hours ? new Date(Math.floor(Date.now() / 60_000) * 60_000 - hours * 3_600_000).toISOString() : null;
  const filter = { applicationId: get("applicationId"), teamId: get("teamId"), outcome: get("outcome"), model: get("model"), requestId: get("requestId"), from, page, pageSize: 50 };
  const list = useQuery({ queryKey: ["requests", filter], queryFn: () => api<Paged<RequestItem>>(`/requests${qs(filter)}`), placeholderData: keepPreviousData, refetchInterval: 10_000 });
  const apps = useQuery({ queryKey: ["applications", "all"], queryFn: () => api<Paged<ApplicationView>>("/applications?pageSize=100") });
  const set = (k: string, v: string) => { const p = new URLSearchParams(params); if (v) p.set(k, v); else p.delete(k); p.delete("page"); setParams(p); };
  const filtered = ["applicationId", "teamId", "outcome", "model", "requestId"].some((k) => params.get(k));
  const [ridError, setRidError] = useState(false);
  const findId = (value: string) => {
    // a malformed id would only come back as an error from the API; say what is wrong next to the field instead
    if (value && !/^req_[0-9a-f]{32}$/i.test(value)) { setRidError(true); return; }
    setRidError(false);
    set("requestId", value.toLowerCase());
  };

  return (
    <>
      <PageHeader title="Request log" subtitle={`Every call through the gateway, newest first · ${RANGES[range]?.label ?? ""} · times in UTC`}
        actions={filtered && <Button onClick={() => setParams(range === "7d" ? {} : { range })}>Clear filters</Button>} />
      <form className="mb-4 flex flex-wrap items-center gap-2" role="search" onSubmit={(e) => { e.preventDefault(); findId(new FormData(e.currentTarget).get("rid")?.toString().trim() ?? ""); }}>
        <select aria-label="Application" className={`${inputClass} w-[calc(50%-4px)] sm:w-52`} value={get("applicationId")} onChange={(e) => set("applicationId", e.target.value)}>
          <option value="">All applications</option>
          {apps.data?.items.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
        </select>
        <select aria-label="Outcome" className={`${inputClass} w-[calc(50%-4px)] sm:w-48`} value={get("outcome")} onChange={(e) => set("outcome", e.target.value)}>
          <option value="">All outcomes</option>
          {Object.entries(OUTCOME_LABEL).map(([k, v]) => <option key={k} value={k}>{v}</option>)}
        </select>
        <select aria-label="Model" className={`${inputClass} w-[calc(50%-4px)] sm:w-40`} value={get("model")} onChange={(e) => set("model", e.target.value)}>
          <option value="">All models</option>
          {["chat-default", "chat-large", "chat-reasoning"].map((m) => <option key={m} value={m}>{m}</option>)}
        </select>
        <select aria-label="Period" className={`${inputClass} w-[calc(50%-4px)] sm:w-40`} value={range} onChange={(e) => set("range", e.target.value)}>
          {Object.entries(RANGES).map(([k, v]) => <option key={k} value={k}>{v.label}</option>)}
        </select>
        <input key={get("requestId")} name="rid" aria-label="Request id" placeholder="Request id, req_…" defaultValue={get("requestId")}
          aria-invalid={ridError || undefined} aria-describedby={ridError ? "rid-error" : undefined} onChange={() => setRidError(false)}
          className={`${inputClass} min-w-0 flex-1 font-mono text-[13px] sm:w-72 sm:flex-none`} />
        <Button type="submit">Find</Button>
        {ridError && <p id="rid-error" role="alert" className="w-full text-[12.5px] text-red-700">A request id is req_ followed by 32 letters and digits, as in the x-tollgate-request-id header.</p>}
      </form>
      {list.isPending ? <Loading /> : list.isError ? <ErrorNote error={list.error} retry={() => void list.refetch()} /> : list.data.total === 0 ? (
        <Empty title="No requests match">{filtered ? "Change or clear the filters." : "No traffic in this period yet. Send a call with a virtual key and it appears here within a few seconds."}</Empty>
      ) : (
        <>
          <Table dense head={["Time (UTC)", "Request", "Application", "Model", "Outcome", "Tokens in / out", "Cost, USD", "Latency", "Guardrails"]} caption="Requests">
            {list.data.items.map((r) => (
              <tr key={r.id} className="cursor-pointer hover:bg-slate-50" onClick={() => navigate(`/requests/${r.id}`)}>
                <Td className="num whitespace-nowrap text-slate-700">{stamp(r.createdAt)}</Td>
                <Td><Link to={`/requests/${r.id}`} onClick={(e) => e.stopPropagation()} className="whitespace-nowrap font-mono text-[12.5px] text-brand hover:underline" title={r.id}>{r.id.slice(0, 14)}…</Link></Td>
                <Td className="whitespace-nowrap font-mono text-[12.5px]">{r.application ?? "—"}</Td>
                <Td className="whitespace-nowrap font-mono text-[12.5px]">{r.modelAlias ?? "—"}{r.model && <div className="text-[12px] text-slate-600">{r.provider}/{r.model}</div>}</Td>
                <Td className="whitespace-nowrap"><OutcomeBadge outcome={r.outcome} fallback={r.fallbackCount > 0} /> <span className="num ml-1 text-slate-600">{r.httpStatus}</span></Td>
                <Td className="num whitespace-nowrap">{tokens(r.inputTokens)} / {tokens(r.outputTokens)}{r.usageEstimated && <span title="Estimated: the provider reported no usage" className="text-amber-800"> est.</span>}</Td>
                <Td className="num">{money(r.costUsd, true)}</Td>
                <Td className="num whitespace-nowrap">{ms(r.latencyMs)}{r.addedMs != null && <div className="text-[12px] text-slate-600" title="Added by Tollgate: total latency minus time at the provider">{ms(r.addedMs)} added</div>}</Td>
                <Td><span className="flex flex-wrap gap-1">{r.guardrails.map((g) => { const [guardrail = "", action = ""] = g.split(":"); return <GuardrailBadge key={g} guardrail={guardrail} action={action} />; })}</span></Td>
              </tr>
            ))}
          </Table>
          <Pager page={list.data.page} pageSize={list.data.pageSize} total={list.data.total} onPage={(p) => { const n = new URLSearchParams(params); n.set("page", String(p)); setParams(n); }} />
        </>
      )}
    </>
  );
}
