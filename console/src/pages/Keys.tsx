import { useMemo, useState } from "react";
import { Link, useNavigate } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, type AppStatus, type ApplicationSummaries } from "../api";
import { ago, day, money, month, tokens } from "../format";
import { useSession } from "../session";
import { Badge, Banner, BudgetBar, Button, Chip, ErrorNote, Loading, PageHeader, StatusBadge, Table, Td, inputClass } from "../components/ui";
import { CreateKeyDialog } from "../components/KeyDialogs";

const FILTERS: { key: "all" | AppStatus; label: string }[] = [
  { key: "all", label: "All" },
  { key: "active", label: "Active" },
  { key: "near_limit", label: "Near budget" },
  { key: "over_budget", label: "Over budget" },
  { key: "no_active_key", label: "No active key" },
];

/** S-03: applications with their keys, limits and budget use. Finance sees it without Create key, Rotate and Revoke. */
export function KeysPage() {
  const { can } = useSession();
  const navigate = useNavigate();
  const [filter, setFilter] = useState<"all" | AppStatus>("all");
  const [team, setTeam] = useState("");
  const [find, setFind] = useState("");
  const [creating, setCreating] = useState(false);
  const data = useQuery({ queryKey: ["applications", "summary"], queryFn: () => api<ApplicationSummaries>("/applications/summary"), refetchInterval: 15_000 });

  const rows = useMemo(() => {
    const needle = find.trim().toLowerCase();
    return (data.data?.items ?? []).filter((a) =>
      (filter === "all" || a.status === filter) && (!team || a.team.id === team) &&
      (!needle || a.name.includes(needle) || (a.keyPrefix ?? "").toLowerCase().startsWith(needle)));
  }, [data.data, filter, team, find]);

  if (data.isPending) return <Loading />;
  if (data.isError) return <><PageHeader title="Keys and budgets" /><ErrorNote error={data.error} retry={() => void data.refetch()} /></>;
  const d = data.data;
  const teams = [...new Map(d.items.map((a) => [a.team.id, a.team])).values()].sort((a, b) => a.name.localeCompare(b.name));
  const over = d.items.filter((a) => a.status === "over_budget" && a.budget?.mode === "hard");
  const near = d.items.filter((a) => a.status === "near_limit");

  return (
    <>
      <PageHeader title="Keys and budgets" subtitle={`Applications with their keys, limits and budget use · ${month(d.periodStart)}`}
        actions={<>
          <input type="search" aria-label="Find application or key prefix" placeholder="Find application or key prefix" className={`${inputClass} w-full sm:w-64`} value={find} onChange={(e) => setFind(e.target.value)} />
          {can("manageKeys") && <Button variant="primary" onClick={() => setCreating(true)}>+ Create key</Button>}
        </>} />
      {over.map((a) => (
        <Banner key={a.id} tone="red" title={`${a.name} has spent its hard budget`}
          action={can("manageBudgets") && <Link className="font-medium text-brand underline" to={`/applications/${a.id}#budget`}>Raise the limit</Link>}>
          Calls are being refused with 402 budget_exceeded until the period resets on {day(d.resetsAt)}, 00:00 UTC. {money(a.budget!.spentUsd)} of {money(a.budget!.limitUsd)} spent.
        </Banner>
      ))}
      {near.length > 0 && (
        <Banner tone="amber" title={`${near.length} ${near.length === 1 ? "application has" : "applications have"} used 80% or more of the budget`}>
          {near.map((a) => a.name).join(", ")}. Calls continue; a hard budget refuses them at 100%.
        </Banner>
      )}
      <div className="mb-4 flex flex-wrap items-center justify-between gap-3">
        <div className="flex flex-wrap gap-2" role="group" aria-label="Filter by status">
          {FILTERS.map((f) => <Chip key={f.key} active={filter === f.key} onClick={() => setFilter(f.key)}>{f.label} <span className="num text-slate-500">{d.counts[f.key] ?? 0}</span></Chip>)}
        </div>
        <select aria-label="Team" className={`${inputClass} w-44`} value={team} onChange={(e) => setTeam(e.target.value)}>
          <option value="">All teams</option>
          {teams.map((t) => <option key={t.id} value={t.id}>{t.name}</option>)}
        </select>
      </div>
      <Table head={["Application", "Key prefix", "Rate limits", "Monthly budget", "Budget used", "Status", "Last used", ""]} caption="Applications">
        {rows.map((a) => (
          <tr key={a.id} className="cursor-pointer hover:bg-slate-50" onClick={() => navigate(`/applications/${a.id}`)}>
            <Td className="whitespace-nowrap"><Link to={`/applications/${a.id}`} onClick={(e) => e.stopPropagation()} className="font-mono text-[13px] font-medium text-slate-900 hover:text-brand hover:underline">{a.name}</Link><div className="text-[12.5px] text-slate-600">{a.team.name}</div></Td>
            <Td mono className="whitespace-nowrap text-slate-700">{a.keyPrefix ? `${a.keyPrefix}…` : "—"}</Td>
            <Td className="num whitespace-nowrap">{a.limits.requestsPerMinute} rpm · {tokens(a.limits.tokensPerMinute)} tpm<div className="text-[12.5px] text-slate-600">{a.limits.maxConcurrent} concurrent</div></Td>
            <Td className="num whitespace-nowrap">{a.budget ? <span className="inline-flex items-center gap-2">{money(a.budget.limitUsd)} <Badge tone={a.budget.mode === "hard" ? "grey" : "indigo"} dot={false}>{a.budget.mode}</Badge></span> : "None"}</Td>
            <Td>{a.budget ? <BudgetBar used={a.budget.usedPct} warnAt={a.budget.warnAtPct} label={`${a.name} budget used`} /> : "—"}</Td>
            <Td><StatusBadge status={a.status} /></Td>
            <Td className="whitespace-nowrap text-slate-700">{ago(a.lastUsedAt)}</Td>
            <Td className="text-slate-400" ><span aria-hidden>›</span></Td>
          </tr>
        ))}
      </Table>
      {rows.length === 0 && <p className="mt-3 text-slate-600">No application matches these filters.</p>}
      <p className="mt-4 text-[12.5px] text-slate-600">Only the 12-character prefix of a key is shown. The secret appears once, when the key is created.{!can("manageKeys") && " Your role sees this screen without Create key, Rotate and Revoke."}</p>
      {can("manageKeys") && <CreateKeyDialog open={creating} onClose={() => setCreating(false)} applications={d.items.filter((a) => a.status !== undefined)} />}
    </>
  );
}
