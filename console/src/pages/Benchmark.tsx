import report from "../data/benchmark.json";
import { Badge, PageHeader, Panel, Table, Td } from "../components/ui";
import { day } from "../format";

interface Gate { metric: string; value: number; gate: string; target: string; passed: boolean }
const pct1 = (v: number) => `${(v * 100).toFixed(1)}%`;

/** S-09: the published guardrail benchmark. CI runs it on every change and fails below its gates (docs/benchmark.md). */
export function BenchmarkPage() {
  const gates = report.gates as Gate[];
  const l = report.latencyMs;
  return (
    <>
      <PageHeader title="Benchmark" subtitle={<>Guardrail quality on {report.dataset.prompts} labelled prompts · published {day(report.date)} · threshold {report.injection.threshold.toFixed(2)}</>} />
      <div className="mb-6 grid grid-cols-1 gap-6 lg:grid-cols-2">
        <Panel title="Gates" subtitle="CI fails the build below these" padded={false}>
          <Table head={["Metric", "Result", "Gate", "Target", ""]}>
            {gates.map((g) => (
              <tr key={g.metric}>
                <Td className="min-w-[140px]">{g.metric}</Td>
                <Td className="num font-medium">{g.value <= 1 ? pct1(g.value) : g.value}</Td>
                <Td className="num whitespace-nowrap text-slate-600">{g.gate}</Td>
                <Td className="num whitespace-nowrap text-slate-600">{g.target}</Td>
                <Td><Badge tone={g.passed ? "green" : "red"}>{g.passed ? "Passed" : "Failed"}</Badge></Td>
              </tr>
            ))}
          </Table>
        </Panel>
        <Panel title="Injection classifier" subtitle={<span className="text-model">model-based</span>}>
          <dl className="grid grid-cols-1 gap-y-1 sm:grid-cols-[220px_1fr] sm:gap-y-2">
            <dt className="text-slate-600">False positives, benign prompts</dt><dd className="num">{pct1(report.injection.falsePositiveRate)}</dd>
            <dt className="text-slate-600">Recall, direct attacks</dt><dd className="num">{pct1(report.injection.recallDirect)}</dd>
            <dt className="text-slate-600">Recall, indirect attacks</dt><dd className="num">{pct1(report.injection.recallIndirect)} <span className="text-slate-600">(reported, not gated)</span></dd>
            <dt className="text-slate-600">Model</dt><dd className="font-mono text-[12.5px]">{report.models.injection}</dd>
          </dl>
          <p className="mt-3 text-[12.5px] text-slate-600">Indirect attacks hidden in documents are the weak spot; policies for agents that read untrusted documents should enforce it with care.</p>
        </Panel>
      </div>
      <div className="grid grid-cols-1 gap-6 lg:grid-cols-2">
        <Panel title="Redaction" subtitle="share of labelled values replaced">
          <dl className="grid grid-cols-1 gap-y-1 sm:grid-cols-[220px_1fr] sm:gap-y-2">
            <dt className="text-slate-600">Patterns (email, phone, IBAN, card, IP)</dt><dd className="num">{pct1(report.redaction.recallPatterns)}</dd>
            <dt className="text-slate-600">Names <span className="text-model">(model)</span></dt><dd className="num">{pct1(report.redaction.recallNames)}</dd>
            <dt className="text-slate-600">Secrets</dt><dd className="num">{pct1(report.redaction.recallSecrets)}</dd>
            <dt className="text-slate-600">Restored in answers</dt><dd className="num">{pct1(report.roundTrip.restored)} whole · {pct1(report.roundTrip.restoredInStreams)} streamed</dd>
          </dl>
        </Panel>
        <Panel title="Latency of the guard stage" subtitle="ms, one request at a time">
          <Table head={["Stage", "p50", "p95", "p99"]}>
            {(["patterns", "names", "classifier", "total"] as const).map((k) => (
              <tr key={k}><Td className="capitalize">{k}</Td><Td className="num">{l[k].p50}</Td><Td className="num">{l[k].p95}</Td><Td className="num">{l[k].p99}</Td></tr>
            ))}
          </Table>
        </Panel>
      </div>
    </>
  );
}
