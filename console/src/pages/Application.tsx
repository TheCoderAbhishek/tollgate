import { useEffect, useState } from "react";
import { Link, useParams } from "react-router";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { api, ApiError, type ApplicationSummaries, type ApplicationView, type IssuedKey, type KeyView } from "../api";
import { ago, day, money, tokens } from "../format";
import { useSession } from "../session";
import { Badge, Banner, BudgetBar, Button, CopyText, Dialog, ErrorNote, Field, Loading, PageHeader, Panel, StatusBadge, Table, Td, fieldClass, useToast } from "../components/ui";
import { CreateKeyDialog, IssuedKeyDialog } from "../components/KeyDialogs";

const KEY_TONE = { active: "green", expired: "grey", revoked: "grey" } as const;

/** An application (S-03, row opened): keys with created and last-use dates, budget and limits, rotate and revoke. */
export function ApplicationPage() {
  const { id = "" } = useParams();
  const { can } = useSession();
  const toast = useToast();
  const queries = useQueryClient();
  const app = useQuery({ queryKey: ["application", id], queryFn: () => api<ApplicationView>(`/applications/${id}`) });
  const keys = useQuery({ queryKey: ["application", id, "keys"], queryFn: () => api<KeyView[]>(`/applications/${id}/keys`) });
  const summary = useQuery({ queryKey: ["applications", "summary"], queryFn: () => api<ApplicationSummaries>("/applications/summary") });
  const [creating, setCreating] = useState(false);
  const [issued, setIssued] = useState<{ key: IssuedKey; title: string } | null>(null);
  const [revoking, setRevoking] = useState<KeyView | null>(null);
  const [rotating, setRotating] = useState<KeyView | null>(null);

  const rotate = useMutation({
    mutationFn: (k: KeyView) => api<IssuedKey>(`/keys/${k.id}/rotate`, { method: "POST" }),
    onSuccess: (k) => { setRotating(null); setIssued({ key: k, title: "Key rotated" }); void queries.invalidateQueries(); },
    onError: (e) => toast({ tone: "red", title: "The key was not rotated", body: (e as Error).message }),
  });
  const revoke = useMutation({
    mutationFn: (k: KeyView) => api<void>(`/keys/${k.id}`, { method: "DELETE" }),
    onSuccess: (_, k) => { setRevoking(null); toast({ tone: "green", title: `Key ${k.name} revoked`, body: "Calls with it are refused from now on." }); void queries.invalidateQueries(); },
    onError: (e) => toast({ tone: "red", title: "The key was not revoked", body: (e as Error).message }),
  });

  if (app.isPending) return <Loading />;
  if (app.isError) return <><PageHeader title="Application" crumbs={[{ to: "/keys", label: "Keys and budgets" }]} /><ErrorNote error={app.error} /></>;
  const a = app.data;
  const s = summary.data?.items.find((x) => x.id === id);

  return (
    <>
      <PageHeader crumbs={[{ to: "/keys", label: "Keys and budgets" }]} title={<span className="font-mono">{a.name}</span>}
        subtitle={<>{a.team.name} · policy <Link className="text-brand hover:underline" to={can("manageGuardrails") ? `/policies/${a.policy.id}` : "#"}>{a.policy.name}</Link>{a.description && <> · {a.description}</>}</>}
        actions={<>
          <Link to={`/requests?applicationId=${a.id}`} className="inline-flex h-9 items-center rounded-md border border-slate-300 bg-white px-3.5 font-medium hover:bg-slate-50">Request log</Link>
          {can("manageKeys") && <Button variant="primary" onClick={() => setCreating(true)}>+ Create key</Button>}
        </>} />
      {s?.status === "over_budget" && s.budget && (
        <Banner tone="red" title="Budget spent">{s.budget.mode === "hard" ? <>Calls are refused with 402 budget_exceeded until {day(summary.data!.resetsAt)}, 00:00 UTC.</> : <>The budget is soft: calls continue.</>} {money(s.budget.spentUsd)} of {money(s.budget.limitUsd)}.</Banner>
      )}
      {s?.status === "near_limit" && s.budget && <Banner tone="amber" title={`${Math.round(s.budget.usedPct)}% of the budget used`}>{money(s.budget.spentUsd)} of {money(s.budget.limitUsd)} this month.</Banner>}
      <div className="mb-6 grid grid-cols-1 gap-6 lg:grid-cols-2">
        <BudgetPanel summary={s} canEdit={can("manageBudgets")} resetsAt={summary.data?.resetsAt} />
        <Panel title="Limits" subtitle={`from policy ${a.policy.name}`}>
          {s ? (
            <dl className="grid grid-cols-1 gap-y-1 text-[14px] sm:grid-cols-[160px_1fr] sm:gap-y-2">
              <dt className="text-slate-600">Requests</dt><dd className="num">{s.limits.requestsPerMinute} per minute</dd>
              <dt className="text-slate-600">Tokens</dt><dd className="num">{tokens(s.limits.tokensPerMinute)} per minute</dd>
              <dt className="text-slate-600">Concurrent requests</dt><dd className="num">{s.limits.maxConcurrent}</dd>
              <dt className="text-slate-600">Status</dt><dd><StatusBadge status={s.status} /></dd>
            </dl>
          ) : <Loading />}
          <p className="mt-3 text-[12.5px] text-slate-600">Limits apply to each key. Administrators change them in the policy.</p>
        </Panel>
      </div>
      <h2 className="mb-2 text-[15px] font-semibold">Keys</h2>
      {keys.isError ? <ErrorNote error={keys.error} /> : (
        <Table head={["Name", "Prefix", "Status", "Created", "Last used", "Expires", ""]} caption="Keys">
          {(keys.data ?? []).map((k) => (
            <tr key={k.id}>
              <Td className="whitespace-nowrap font-medium">{k.name}</Td>
              <Td mono className="whitespace-nowrap">{k.prefix}…</Td>
              <Td><Badge tone={KEY_TONE[k.status]}>{k.status === "active" ? "Active" : k.status === "revoked" ? "Revoked" : "Expired"}</Badge></Td>
              <Td className="whitespace-nowrap">{day(k.createdAt)}{k.rotatedAt && <div className="text-[12.5px] text-slate-600">rotated {day(k.rotatedAt)}</div>}</Td>
              <Td className="whitespace-nowrap">{ago(k.lastUsedAt)}</Td>
              <Td className="whitespace-nowrap">{k.expiresAt ? day(k.expiresAt) : "Never"}</Td>
              <Td className="text-right">
                {can("manageKeys") && k.status === "active" && (
                  <span className="inline-flex gap-2">
                    <Button onClick={() => setRotating(k)}>Rotate</Button>
                    <Button variant="danger" onClick={() => setRevoking(k)}>Revoke</Button>
                  </span>
                )}
              </Td>
            </tr>
          ))}
        </Table>
      )}
      <p className="mt-3 text-[12.5px] text-slate-600">Rotating issues a new secret under the same key at once; the old secret stops working. Revoking ends the key for good.</p>

      {can("manageKeys") && summary.data && <CreateKeyDialog open={creating} onClose={() => setCreating(false)} applications={summary.data.items} fixedApplication={a.id} />}
      {issued && <IssuedKeyDialog open issued={issued.key} application={a.name} title={issued.title} onClose={() => setIssued(null)} />}
      <Dialog open={!!rotating} title="Rotate key" onClose={() => setRotating(null)}
        footer={<><Button onClick={() => setRotating(null)}>Cancel</Button><Button variant="primary" busy={rotate.isPending} onClick={() => rotating && rotate.mutate(rotating)}>Rotate key</Button></>}>
        <p>Rotate key <b>{rotating?.name}</b> (<code className="font-mono">{rotating?.prefix}…</code>) of <b className="font-mono">{a.name}</b>?</p>
        <p className="mt-2 text-slate-600">A new secret is issued and shown once. The current secret stops working at once, so every client that uses it needs the new one.</p>
      </Dialog>
      <Dialog open={!!revoking} title="Revoke key" onClose={() => setRevoking(null)}
        footer={<><Button onClick={() => setRevoking(null)}>Cancel</Button><Button variant="danger" busy={revoke.isPending} onClick={() => revoking && revoke.mutate(revoking)}>Revoke key</Button></>}>
        <p>Revoke key <b>{revoking?.name}</b> (<code className="font-mono">{revoking?.prefix}…</code>) of <b className="font-mono">{a.name}</b>?</p>
        <p className="mt-2 text-slate-600">Calls with this key are refused with 401 from the next request. This cannot be undone: clients that use this key need another one to keep calling.</p>
        {(keys.data ?? []).filter((k) => k.status === "active").length === 1 && <Banner tone="amber" title="This is the last active key">{a.name} will have no key that can call the gateway.</Banner>}
      </Dialog>
    </>
  );
}

function BudgetPanel({ summary, canEdit, resetsAt }: { summary: ApplicationSummaries["items"][number] | undefined; canEdit: boolean; resetsAt?: string }) {
  const budget = summary?.budget;
  const [limit, setLimit] = useState("");
  const [invalid, setInvalid] = useState(false);
  const toast = useToast();
  const queries = useQueryClient();
  useEffect(() => { if (budget) setLimit(Number(budget.limitUsd).toFixed(2)); }, [budget?.limitUsd]); // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => { if (window.location.hash === "#budget") document.querySelector<HTMLInputElement>("[data-budget-limit]")?.focus(); }, [budget?.id]);
  const save = useMutation({
    mutationFn: () => api(`/budgets/${budget!.id}`, { method: "PUT", json: { limitUsd: Number(limit.trim()) } }),
    onSuccess: () => { toast({ tone: "green", title: "Budget saved", body: `New limit ${money(limit)} applies to the next request.` }); void queries.invalidateQueries(); },
  });
  const err = save.error instanceof ApiError ? save.error : null;
  return (
    <Panel title="Monthly budget" subtitle={resetsAt ? `resets ${day(resetsAt)}, 00:00 UTC` : undefined}>
      {!summary ? <Loading /> : !budget ? <p className="text-slate-600">No budget is set for this application; its team budget still applies.</p> : (
        <div id="budget">
          <p className="num text-[22px] font-semibold">{money(budget.spentUsd)} <span className="text-[14px] font-normal text-slate-600">of {money(budget.limitUsd)} USD · {budget.mode}</span></p>
          <div className="mt-2"><BudgetBar used={budget.usedPct} warnAt={budget.warnAtPct} width="w-40 sm:w-72" /></div>
          <p className="mt-2 text-[13px] text-slate-600">Warning at {budget.warnAtPct}%. {budget.mode === "hard" ? "At 100% calls are refused with 402." : "Soft: calls continue past 100% and are recorded."}</p>
          {canEdit && (
            <form className="mt-4 flex flex-wrap items-end gap-2" noValidate onSubmit={(e) => {
              e.preventDefault();
              // whole dollars or cents only; anything else would reach the API as null
              if (!/^\d+(\.\d{1,2})?$/.test(limit.trim())) { setInvalid(true); return; }
              setInvalid(false); save.mutate();
            }}>
              <div className="w-full sm:w-48"><Field label="Limit (USD per month)" error={invalid ? "Enter an amount in US dollars, for example 450 or 450.50." : err?.fields.limitUsd?.[0] ?? (err && !Object.keys(err.fields).length ? err.message : undefined)}>
                {(id) => <input id={id} data-budget-limit inputMode="decimal" aria-invalid={invalid || !!err || undefined} className={`${fieldClass} num`} value={limit} onChange={(e) => { setLimit(e.target.value); setInvalid(false); }} />}
              </Field></div>
              <div className="mb-4"><Button type="submit" variant="primary" busy={save.isPending} disabled={!limit || Number(limit) === Number(budget.limitUsd)}>Save limit</Button></div>
            </form>
          )}
          {err?.requestId && <p className="text-[12.5px] text-slate-600">Request id <CopyText value={err.requestId} /></p>}
        </div>
      )}
    </Panel>
  );
}
