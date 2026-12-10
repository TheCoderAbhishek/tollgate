import { createContext, useCallback, useContext, useEffect, useId, useRef, useState, type ButtonHTMLAttributes, type ReactNode } from "react";
import { Link } from "react-router";
import { ApiError, type AppStatus } from "../api";
import { pct } from "../format";

// The components of the console design (PRD UX guidelines): button, badge, table, panel, dialog, toast, budget bar.

const cx = (...c: (string | false | null | undefined)[]) => c.filter(Boolean).join(" ");

type Variant = "primary" | "secondary" | "danger" | "ghost";
export function Button({ variant = "secondary", className, busy, children, ...rest }: ButtonHTMLAttributes<HTMLButtonElement> & { variant?: Variant; busy?: boolean }) {
  const styles: Record<Variant, string> = {
    primary: "bg-brand text-white hover:bg-brand-700 border border-brand",
    secondary: "bg-white text-slate-800 border border-slate-300 hover:bg-slate-50",
    danger: "bg-red-700 text-white border border-red-700 hover:bg-red-800",
    ghost: "text-brand hover:bg-brand-50 border border-transparent",
  };
  return (
    <button
      type="button"
      {...rest}
      aria-busy={busy || undefined}
      disabled={rest.disabled || busy}
      className={cx("inline-flex h-9 items-center justify-center gap-2 rounded-md px-3.5 text-[14px] font-medium transition-colors disabled:cursor-not-allowed disabled:opacity-60", styles[variant], className)}
    >
      {busy && <span className="h-3.5 w-3.5 animate-spin rounded-full border-2 border-current border-t-transparent" aria-hidden />}
      {children}
    </button>
  );
}

export type Tone = "green" | "amber" | "red" | "grey" | "indigo" | "magenta" | "magenta-outline";
export function Badge({ tone, children, dot = true, title }: { tone: Tone; children: ReactNode; dot?: boolean; title?: string }) {
  const styles: Record<Tone, string> = {
    green: "bg-green-50 text-green-800 border-green-300",
    amber: "bg-amber-50 text-amber-800 border-amber-300",
    red: "bg-red-50 text-red-700 border-red-300",
    grey: "bg-slate-100 text-slate-700 border-slate-300",
    indigo: "bg-brand-50 text-brand-700 border-brand-100",
    magenta: "bg-model-50 text-model border-fuchsia-300",
    "magenta-outline": "bg-white text-model border-model",
  };
  const dots: Record<Tone, string> = {
    green: "bg-green-600", amber: "bg-amber-500", red: "bg-red-600", grey: "bg-slate-500", indigo: "bg-brand",
    magenta: "bg-model", "magenta-outline": "bg-model",
  };
  return (
    <span title={title} className={cx("inline-flex items-center gap-1.5 whitespace-nowrap rounded-full border px-2 py-0.5 text-[12px] font-medium", styles[tone])}>
      {dot && <span className={cx("h-1.5 w-1.5 rounded-full", dots[tone])} aria-hidden />}
      {children}
    </span>
  );
}

const STATUS: Record<AppStatus, { tone: Tone; label: string }> = {
  active: { tone: "green", label: "Active" },
  near_limit: { tone: "amber", label: "Near limit" },
  over_budget: { tone: "red", label: "Over budget" },
  no_active_key: { tone: "grey", label: "No active key" },
};
export const StatusBadge = ({ status }: { status: AppStatus }) => <Badge tone={STATUS[status].tone}>{STATUS[status].label}</Badge>;
export const statusLabel = (s: AppStatus) => STATUS[s].label;

/** Indigo below 80%, amber from 80%, red at 100%; the percentage is always printed beside the bar. */
export function BudgetBar({ used, warnAt = 80, width = "w-28", label }: { used: number; warnAt?: number; width?: string; label?: string }) {
  const color = used >= 100 ? "bg-red-600" : used >= warnAt ? "bg-amber-500" : "bg-brand";
  const text = used >= 100 ? "text-red-700" : used >= warnAt ? "text-amber-800" : "text-slate-800";
  return (
    <span className="inline-flex items-center gap-2.5">
      <span className={cx("h-1.5 overflow-hidden rounded-full bg-slate-200", width)} role="meter" aria-valuemin={0} aria-valuemax={100}
        aria-valuenow={Math.min(100, Math.round(used))} aria-label={label ?? "Budget used"}>
        <span className={cx("block h-full rounded-full", color)} style={{ width: `${Math.min(100, Math.max(used > 0 ? 2 : 0, used))}%` }} />
      </span>
      <span className={cx("num w-11 text-right text-[13px] font-medium", text)}>{pct(used)}</span>
    </span>
  );
}

export function Panel({ title, subtitle, actions, children, className, padded = true }: { title?: ReactNode; subtitle?: ReactNode; actions?: ReactNode; children: ReactNode; className?: string; padded?: boolean }) {
  return (
    <section className={cx("rounded-lg border border-slate-200 bg-white", className)}>
      {(title || actions) && (
        <header className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 px-4 pt-4 pb-3 sm:px-5">
          <div className="flex flex-wrap items-baseline gap-x-2">
            {title && <h2 className="text-[15px] font-semibold text-slate-900">{title}</h2>}
            {subtitle && <span className="text-[13px] text-slate-600">{subtitle}</span>}
          </div>
          {actions}
        </header>
      )}
      <div className={padded ? "px-4 pb-5 sm:px-5" : ""}>{children}</div>
    </section>
  );
}

export function PageHeader({ title, subtitle, actions, crumbs }: { title: ReactNode; subtitle?: ReactNode; actions?: ReactNode; crumbs?: { to: string; label: string }[] }) {
  return (
    <div className="mb-6">
      {crumbs && (
        <nav aria-label="Breadcrumb" className="mb-1 flex items-center gap-1.5 text-[13px] text-slate-600">
          {crumbs.map((c) => (
            <span key={c.to} className="flex items-center gap-1.5"><Link to={c.to} className="text-brand hover:underline">{c.label}</Link><span aria-hidden>›</span></span>
          ))}
        </nav>
      )}
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0">
          <h1 className="break-words text-[22px] font-semibold leading-tight text-slate-900 sm:text-[24px]">{title}</h1>
          {subtitle && <p className="mt-1 text-[14px] text-slate-600">{subtitle}</p>}
        </div>
        {actions && <div className="flex w-full flex-wrap items-center gap-2 sm:w-auto">{actions}</div>}
      </div>
    </div>
  );
}

export function Banner({ tone, title, children, action }: { tone: "red" | "amber" | "indigo" | "grey"; title: ReactNode; children?: ReactNode; action?: ReactNode }) {
  const styles = {
    red: "border-red-300 bg-red-50 text-red-800",
    amber: "border-amber-300 bg-amber-50 text-amber-900",
    indigo: "border-brand-100 bg-brand-50 text-brand-700",
    grey: "border-slate-300 bg-slate-100 text-slate-800",
  };
  return (
    <div role={tone === "red" ? "alert" : "status"} className={cx("mb-5 flex flex-wrap items-start justify-between gap-x-4 gap-y-2 rounded-lg border px-4 py-3", styles[tone])}>
      <div className="min-w-0">
        <p className="font-semibold">{title}</p>
        {children && <div className="mt-0.5 text-slate-800">{children}</div>}
      </div>
      {action}
    </div>
  );
}

/** A table whose rows can open a detail; the row link is keyboard reachable. Dense narrows the cell padding, for wide tables. */
export function Table({ head, children, caption, dense }: { head: ReactNode[]; children: ReactNode; caption?: string; dense?: boolean }) {
  return (
    <div className={cx("overflow-x-auto rounded-lg border border-slate-200 bg-white", dense && "[&_td]:px-3 [&_th]:px-3")}>
      <table className="w-full border-collapse text-[13px]">
        {caption && <caption className="sr-only">{caption}</caption>}
        <thead>
          <tr className="border-b border-slate-200 text-left text-[12.5px] text-slate-600">
            {head.map((h, i) => <th key={i} scope="col" className="whitespace-nowrap px-4 py-2.5 font-medium">{h}</th>)}
          </tr>
        </thead>
        <tbody className="divide-y divide-slate-100">{children}</tbody>
      </table>
    </div>
  );
}
export const Td = ({ children, className, mono }: { children?: ReactNode; className?: string; mono?: boolean }) =>
  <td className={cx("px-4 py-3 align-middle", mono && "font-mono text-[12.5px]", className)}>{children}</td>;

export function Empty({ title, children }: { title: string; children?: ReactNode }) {
  return (
    <div className="rounded-lg border border-dashed border-slate-300 bg-white px-4 py-10 text-center sm:px-6">
      <p className="font-semibold text-slate-800">{title}</p>
      {children && <div className="mx-auto mt-2 max-w-xl text-slate-600">{children}</div>}
    </div>
  );
}

export function Loading({ label = "Loading" }: { label?: string }) {
  return <div role="status" className="py-10 text-center text-slate-600"><span className="mr-2 inline-block h-3.5 w-3.5 animate-spin rounded-full border-2 border-slate-400 border-t-transparent align-[-2px]" aria-hidden />{label}…</div>;
}

/** An error in plain language with the request id to quote. A database outage gets the banner of the states table. */
export function ErrorNote({ error, retry }: { error: unknown; retry?: () => void }) {
  const e = error instanceof ApiError ? error : null;
  const message = e?.message ?? "Something went wrong.";
  return (
    <Banner tone="red" title={e && e.status >= 500 ? "The gateway could not load this" : "This could not be loaded"} action={retry && <Button onClick={retry}>Try again</Button>}>
      <p>{message}</p>
      {e?.requestId && <p className="mt-1 text-[13px]">Request id <CopyText value={e.requestId} /></p>}
    </Banner>
  );
}

export function CopyText({ value, label }: { value: string; label?: string }) {
  const [copied, setCopied] = useState(false);
  return (
    <span className="inline-flex items-center gap-1.5">
      <code className="font-mono text-[12.5px]">{label ?? value}</code>
      <button type="button" className="rounded px-1 text-[12px] text-brand hover:underline" aria-label={`Copy ${label ?? value}`}
        onClick={() => { void navigator.clipboard?.writeText(value); setCopied(true); window.setTimeout(() => setCopied(false), 1500); }}>
        {copied ? "Copied" : "Copy"}
      </button>
    </span>
  );
}

// ---- dialog ----
export function Dialog({ open, title, onClose, children, footer, wide }: { open: boolean; title: string; onClose: () => void; children: ReactNode; footer?: ReactNode; wide?: boolean }) {
  const ref = useRef<HTMLDialogElement>(null);
  const titleId = useId();
  useEffect(() => {
    const d = ref.current;
    if (!d) return;
    if (open && !d.open) d.showModal();
    if (!open && d.open) d.close();
  }, [open]);
  return (
    <dialog ref={ref} aria-labelledby={titleId} onCancel={(e) => { e.preventDefault(); onClose(); }}
      className={cx("m-auto rounded-xl border border-slate-200 bg-white p-0 shadow-2xl backdrop:bg-slate-900/40", "max-h-[calc(100dvh-2rem)] max-w-[calc(100vw-2rem)]", wide ? "w-[640px]" : "w-[480px]")}>
      {open && (
        <div>
          <div className="flex items-center justify-between gap-3 border-b border-slate-200 px-4 py-4 sm:px-6">
            <h2 id={titleId} className="text-[17px] font-semibold">{title}</h2>
            <button type="button" onClick={onClose} aria-label="Close" className="rounded p-1 text-slate-500 hover:bg-slate-100">✕</button>
          </div>
          <div className="px-4 py-5 sm:px-6">{children}</div>
          {footer && <div className="flex flex-wrap justify-end gap-2 border-t border-slate-200 px-4 py-4 sm:px-6">{footer}</div>}
        </div>
      )}
    </dialog>
  );
}

// ---- toast: every action confirms within 200 ms ----
interface ToastItem { id: number; tone: "green" | "red"; title: string; body?: ReactNode }
const ToastCtx = createContext<(t: Omit<ToastItem, "id">) => void>(() => {});
export const useToast = () => useContext(ToastCtx);

export function ToastProvider({ children }: { children: ReactNode }) {
  const [items, setItems] = useState<ToastItem[]>([]);
  const push = useCallback((t: Omit<ToastItem, "id">) => {
    const id = Date.now() + Math.random();
    setItems((xs) => [...xs, { ...t, id }]);
    window.setTimeout(() => setItems((xs) => xs.filter((x) => x.id !== id)), 7000);
  }, []);
  return (
    <ToastCtx.Provider value={push}>
      {children}
      <div aria-live="polite" className="fixed right-4 bottom-4 left-4 z-50 flex flex-col gap-2 sm:right-6 sm:bottom-6 sm:left-auto sm:w-96">
        {items.map((t) => (
          <div key={t.id} role="status" className={cx("rounded-lg border bg-white px-4 py-3 shadow-lg", t.tone === "green" ? "border-green-300" : "border-red-300")}>
            <p className={cx("font-semibold", t.tone === "green" ? "text-green-800" : "text-red-700")}>{t.title}</p>
            {t.body && <div className="mt-0.5 text-[13px] text-slate-700">{t.body}</div>}
          </div>
        ))}
      </div>
    </ToastCtx.Provider>
  );
}

export function Field({ label, hint, error, children }: { label: string; hint?: string; error?: string; children: (id: string) => ReactNode }) {
  const id = useId();
  return (
    <div className="mb-4">
      <label htmlFor={id} className="mb-1 block text-[13px] font-medium text-slate-800">{label}</label>
      {children(id)}
      {hint && !error && <p className="mt-1 text-[12.5px] text-slate-600">{hint}</p>}
      {error && <p className="mt-1 text-[12.5px] text-red-700">{error}</p>}
    </div>
  );
}
export const inputClass = "h-9 rounded-md border border-slate-300 bg-white px-3 text-[14px] text-slate-900 placeholder:text-slate-500";
export const fieldClass = `${inputClass} w-full`;

export function Chip({ active, onClick, children }: { active: boolean; onClick: () => void; children: ReactNode }) {
  return (
    <button type="button" aria-pressed={active} onClick={onClick}
      className={cx("inline-flex h-8 items-center gap-1.5 rounded-full border px-3 text-[13px]", active ? "border-brand bg-brand-50 font-medium text-brand-700" : "border-slate-300 bg-white text-slate-700 hover:bg-slate-50")}>
      {children}
    </button>
  );
}

export function Pager({ page, pageSize, total, onPage }: { page: number; pageSize: number; total: number; onPage: (p: number) => void }) {
  const pages = Math.max(1, Math.ceil(total / pageSize));
  const from = total === 0 ? 0 : (page - 1) * pageSize + 1;
  return (
    <div className="mt-3 flex flex-wrap items-center justify-between gap-2 text-[13px] text-slate-600">
      <span className="num">{from.toLocaleString("en-US")}–{Math.min(total, page * pageSize).toLocaleString("en-US")} of {total.toLocaleString("en-US")}</span>
      <div className="flex gap-2">
        <Button disabled={page <= 1} onClick={() => onPage(page - 1)}>Previous</Button>
        <Button disabled={page >= pages} onClick={() => onPage(page + 1)}>Next</Button>
      </div>
    </div>
  );
}

export function Stat({ label, value, unit, sub, to }: { label: string; value: ReactNode; unit?: string; sub?: ReactNode; to?: string }) {
  const body = (
    <>
      <p className="text-[13px] text-slate-600">{label}</p>
      <p className="num mt-1.5 text-[28px] font-semibold leading-none text-slate-900">{value}{unit && <span className="ml-1.5 text-[14px] font-normal text-slate-600">{unit}</span>}</p>
      {sub && <div className="mt-2 text-[13px] text-slate-600">{sub}</div>}
    </>
  );
  return to
    ? <Link to={to} className="block rounded-lg border border-slate-200 bg-white px-5 py-4 hover:border-brand-100 hover:shadow-sm">{body}</Link>
    : <div className="rounded-lg border border-slate-200 bg-white px-5 py-4">{body}</div>;
}
