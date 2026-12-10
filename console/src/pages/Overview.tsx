import { Link, useSearchParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, qs, type Overview, type Team, type Paged } from "../api";
import { count, money, month, day } from "../format";
import { useSession } from "../session";
import { Banner, BudgetBar, Button, Empty, ErrorNote, Loading, PageHeader, Panel, StatusBadge, Stat, Table, Td } from "../components/ui";

/** S-02: who is spending, and what was stopped. A team filter narrows every figure on the page. */
export function OverviewPage() {
  const [params, setParams] = useSearchParams();
  const teamId = params.get("team");
  const { can } = useSession();
  const overview = useQuery({ queryKey: ["overview", teamId], queryFn: () => api<Overview>(`/overview${qs({ teamId })}`), refetchInterval: 15_000 });
  const teams = useQuery({ queryKey: ["teams"], queryFn: () => api<Paged<Team>>("/teams?pageSize=100") });

  if (overview.isPending) return <Loading />;
  if (overview.isError) return <><PageHeader title="Overview" /><ErrorNote error={overview.error} retry={() => void overview.refetch()} /></>;
  const o = overview.data;
  const team = teams.data?.items.find((t) => t.id === teamId);
  const period = `${month(o.periodStart)} to date`;
  const setTeam = (id: string | null) => setParams(id ? { team: id } : {});

  if (o.requests === 0 && !teamId) return (
    <>
      <PageHeader title="Overview" subtitle={period} />
      <Empty title="No traffic yet">
        <p className="mb-3">Create a key for an application, then send a first call through the gateway:</p>
        <pre className="overflow-x-auto rounded-md bg-slate-900 p-4 text-left font-mono text-[12.5px] text-slate-100">{firstCall}</pre>
      </Empty>
    </>
  );

  const over = o.applications.filter((a) => a.status === "over_budget");
  return (
    <>
      <PageHeader title="Overview" subtitle={<>{team ? <>Team <b>{team.name}</b> · </> : null}{period} · resets {day(o.resetsAt)}, 00:00 UTC</>}
        actions={teamId && <Button onClick={() => setTeam(null)}>Show all teams</Button>} />
      {over.map((a) => (
        <Banner key={a.id} tone="red" title={`${a.name} has spent its ${a.budget?.mode} budget`}
          action={can("viewKeys") && <Link className="font-medium text-red-800 underline" to={`/applications/${a.id}`}>Open application</Link>}>
          {a.budget?.mode === "hard"
            ? <>Calls are refused with 402 budget_exceeded until the period resets on {day(o.resetsAt)}, 00:00 UTC. {money(a.budget.spentUsd)} of {money(a.budget.limitUsd)} spent.</>
            : <>The budget is soft: calls continue and are recorded. {money(a.budget?.spentUsd)} of {money(a.budget?.limitUsd)} spent.</>}
        </Banner>
      ))}
      <div className="mb-6 grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-4">
        <Stat label={`Spend, ${period}`} value={money(o.spentUsd)} unit="USD"
          sub={<span className="flex items-center gap-2">of {money(o.budgetUsd)} budgets <BudgetBar used={o.usedPct} width="w-16" label="Spend against budgets" /></span>} />
        <Stat label="Requests" value={count(o.requests)} sub={<>{count(o.completed)} completed · {count(o.rejected)} refused by the gateway</>} to={`/requests${qs({ teamId })}`} />
        <Stat label="Redacted or blocked" value={count(o.redacted + o.blocked)}
          sub={<>{count(o.redacted)} with data replaced · {count(o.blocked)} blocked</>} to={can("viewAudit") ? "/guardrails" : `/requests${qs({ outcome: "blocked", teamId })}`} />
        <Stat label="Refused for budget" value={count(o.budgetRefused)} unit="calls" sub={<>402 budget_exceeded, {period}</>} to={`/requests${qs({ outcome: "budget_exceeded", teamId })}`} />
      </div>
      <div className="grid grid-cols-1 gap-6 lg:grid-cols-[minmax(0,5fr)_minmax(0,8fr)]">
        <Panel title="Spend by team" subtitle={`USD, ${period}`}>
          <ul className="flex flex-col gap-1">
            {o.teams.map((t) => (
              <li key={t.id}>
                <button type="button" onClick={() => setTeam(t.id === teamId ? null : t.id)} aria-pressed={t.id === teamId}
                  className={`grid w-full grid-cols-[minmax(0,1fr)_auto] items-center gap-x-3 gap-y-1 rounded-md px-2 py-2 text-left hover:bg-slate-50 sm:flex sm:justify-between ${t.id === teamId ? "bg-brand-50 ring-1 ring-brand-100" : ""}`}>
                  <span className="truncate font-medium sm:w-28">{t.name}</span>
                  <span className="num text-right sm:w-24">{money(t.spentUsd)}</span>
                  <span className="num hidden text-right text-slate-600 sm:inline sm:w-24">{t.budgetUsd ? `of ${money(t.budgetUsd)}` : "no budget"}</span>
                  <span className="col-span-2 sm:col-span-1">{t.usedPct !== null ? <BudgetBar used={t.usedPct} width="w-40 sm:w-20" label={`${t.name} budget used`} /> : <span className="block sm:w-32" />}</span>
                </button>
              </li>
            ))}
          </ul>
          <p className="mt-3 text-[12.5px] text-slate-600">Select a team to filter the page.</p>
        </Panel>
        <Panel title="Applications by budget used" subtitle={period} padded={false}>
          <Table head={["Application", "Budget", "Used", "Status"]} caption="Applications by budget used">
            {o.applications.slice(0, 8).map((a) => (
              <tr key={a.id} className="hover:bg-slate-50">
                <Td className="whitespace-nowrap">{can("viewKeys") ? <Link to={`/applications/${a.id}`} className="font-mono text-[13px] font-medium text-slate-900 hover:text-brand hover:underline">{a.name}</Link> : <span className="font-mono text-[13px] font-medium">{a.name}</span>}
                  <div className="text-[12.5px] text-slate-600">{a.team.name}</div></Td>
                <Td className="num whitespace-nowrap">{a.budget ? <>{money(a.budget.spentUsd)} <span className="text-slate-600">of {money(a.budget.limitUsd)}</span></> : "—"}</Td>
                <Td>{a.budget ? <BudgetBar used={a.budget.usedPct} warnAt={a.budget.warnAtPct} label={`${a.name} budget used`} /> : "—"}</Td>
                <Td><StatusBadge status={a.status} /></Td>
              </tr>
            ))}
          </Table>
        </Panel>
      </div>
      <p className="mt-4 text-[12.5px] text-slate-600">
        Shadow flags of the injection classifier ({count(o.flagged)} in {period}) are counted on the guardrail screen, not above.
        {o.guardrailErrors > 0 && <> Guardrail failures this month: {count(o.guardrailErrors)}.</>}
      </p>
    </>
  );
}

const firstCall = `curl ${window.location.origin}/v1/chat/completions \\
  -H "Authorization: Bearer $TOLLGATE_KEY" \\
  -H "Content-Type: application/json" \\
  -d '{"model": "chat-default", "messages": [{"role": "user", "content": "Hello"}]}'`;
