import { Fragment, useState } from "react";
import { useSearchParams } from "react-router";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { api, qs, type AuditItem, type Paged } from "../api";
import { stamp } from "../format";
import { Badge, Button, Empty, ErrorNote, Loading, PageHeader, Pager, Table, Td, inputClass } from "../components/ui";

const ACTIONS: [string, string][] = [
  ["", "All actions"], ["sign_in", "Sign-ins"], ["sign_in.failed", "Failed sign-ins"], ["key.", "Keys"], ["budget.", "Budgets"],
  ["policy.", "Policies"], ["application.", "Applications"], ["team.", "Teams"],
];

/** S-08: who changed what, and when. Each event shows only the parts that changed; secrets never appear. */
export function AuditPage() {
  const [params, setParams] = useSearchParams();
  const get = (k: string) => params.get(k) ?? "";
  const [open, setOpen] = useState<string | null>(params.get("id"));
  const filter = { id: get("id"), action: get("action"), targetId: get("targetId"), page: Number(get("page") || 1), pageSize: 50 };
  const list = useQuery({ queryKey: ["audit", filter], queryFn: () => api<Paged<AuditItem>>(`/audit${qs(filter)}`), placeholderData: keepPreviousData });
  const set = (k: string, v: string) => { const p = new URLSearchParams(params); if (v) p.set(k, v); else p.delete(k); p.delete("page"); p.delete("id"); setParams(p); };

  return (
    <>
      <PageHeader title="Audit" subtitle="Every change to keys, budgets, policies and sign-ins, newest first · times in UTC"
        actions={(get("targetId") || get("id") || get("action")) && <Button onClick={() => setParams({})}>Show all</Button>} />
      <div className="mb-4 flex gap-2">
        <select aria-label="Action" className={`${inputClass} w-full sm:w-52`} value={get("action")} onChange={(e) => set("action", e.target.value)}>
          {ACTIONS.map(([v, l]) => <option key={v} value={v}>{l}</option>)}
        </select>
      </div>
      {list.isPending ? <Loading /> : list.isError ? <ErrorNote error={list.error} retry={() => void list.refetch()} /> : list.data.total === 0 ? <Empty title="No audit events match" /> : (
        <>
          <Table head={["Time (UTC)", "Who", "Action", "Target", "Change", ""]} caption="Audit events">
            {list.data.items.map((e) => (
              <Fragment key={e.id}>
                <tr className={open === e.id ? "bg-brand-50/40" : undefined}>
                  <Td className="num whitespace-nowrap text-slate-700">{stamp(e.createdAt)}</Td>
                  <Td>{e.actorLabel}{e.actorRole && <div className="text-[12.5px] text-slate-600">{e.actorRole}</div>}</Td>
                  <Td><Badge tone={e.action.endsWith("failed") ? "red" : e.action === "budget.warning" ? "amber" : "grey"} dot={false}><span className="font-mono">{e.action}</span></Badge></Td>
                  <Td className="whitespace-nowrap">{e.targetLabel ?? "—"}{e.targetType && <div className="text-[12.5px] text-slate-600">{e.targetType}</div>}</Td>
                  <Td className="max-w-[420px] min-w-[200px] truncate text-slate-700">{summary(e)}</Td>
                  <Td>{(e.before || e.after) && <Button variant="ghost" aria-expanded={open === e.id} onClick={() => setOpen(open === e.id ? null : e.id)}>{open === e.id ? "Hide" : "Details"}</Button>}</Td>
                </tr>
                {open === e.id && (
                  <tr><td colSpan={6} className="bg-slate-50 px-4 py-3">
                    <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
                      <div><p className="mb-1 text-[12.5px] font-medium text-slate-600">Before</p><pre className="overflow-x-auto rounded bg-white p-3 font-mono text-[12px]">{e.before ? JSON.stringify(e.before, null, 2) : "—"}</pre></div>
                      <div><p className="mb-1 text-[12.5px] font-medium text-slate-600">After</p><pre className="overflow-x-auto rounded bg-white p-3 font-mono text-[12px]">{e.after ? JSON.stringify(e.after, null, 2) : "—"}</pre></div>
                    </div>
                    <p className="mt-2 text-[12.5px] text-slate-600">Event <span className="font-mono">{e.id}</span>{e.sourceIp && <> · from {e.sourceIp}</>}</p>
                  </td></tr>
                )}
              </Fragment>
            ))}
          </Table>
          <Pager page={list.data.page} pageSize={list.data.pageSize} total={list.data.total} onPage={(p) => { const n = new URLSearchParams(params); n.set("page", String(p)); setParams(n); }} />
        </>
      )}
    </>
  );
}

/** The changed values as path: before → after, so a nested policy change reads as one line. */
function summary(e: AuditItem) {
  const after = e.after ?? {};
  if (!e.before) return Object.entries(after).slice(0, 4).map(([k, v]) => `${k}: ${short(v)}`).join(" · ");
  const out: string[] = [];
  diff(e.before, after, "", out);
  return out.join(" · ") || "No visible change";
}

function diff(a: unknown, b: unknown, path: string, out: string[]) {
  const isObj = (v: unknown): v is Record<string, unknown> => typeof v === "object" && v !== null && !Array.isArray(v);
  if (isObj(a) && isObj(b)) {
    for (const k of new Set([...Object.keys(a), ...Object.keys(b)])) diff(a[k], b[k], path ? `${path}.${k}` : k, out);
    return;
  }
  if (JSON.stringify(a) !== JSON.stringify(b)) out.push(`${path}: ${short(a)} → ${short(b)}`);
}
const short = (v: unknown) => { const s = typeof v === "string" ? v : JSON.stringify(v); return s && s.length > 60 ? `${s.slice(0, 57)}…` : s ?? "—"; };
