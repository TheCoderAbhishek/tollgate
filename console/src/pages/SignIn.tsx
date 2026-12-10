import { useState, type FormEvent } from "react";
import { Link, Navigate, useNavigate, useSearchParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, ApiError, type Role, type Session } from "../api";
import { demoSignIn, useSession } from "../session";
import { Banner, Button, CopyText, Field, fieldClass } from "../components/ui";

const ROLES: { role: Role; label: string; who: string; sees: string }[] = [
  { role: "administrator", label: "Administrator", who: "Ananya Krishnan", sees: "Everything: keys, budgets, limits, guardrails, audit" },
  { role: "finance", label: "Finance", who: "Marcus Hill", sees: "Spend, budgets and keys; no guardrail settings" },
  { role: "security", label: "Security", who: "Lena Vogel", sees: "Guardrails, policies and audit; no keys or budgets" },
];

/** S-01: sign in with email and password, or as a demonstration user of a role. */
export function SignIn() {
  const { session, signIn } = useSession();
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const next = safeNext(params.get("next"));
  const expired = params.get("expired") === "1";
  const reset = params.get("reset") === "1";
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [error, setError] = useState<ApiError | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const demo = useQuery({ queryKey: ["demo"], queryFn: () => api<{ enabled: boolean }>("/auth/demo"), staleTime: Infinity, retry: false });

  if (session) return <Navigate to={next} replace />;

  const done = (s: Session) => { signIn(s); navigate(next, { replace: true }); };
  const run = async (what: string, f: () => Promise<Session>) => {
    setBusy(what);
    setError(null);
    try { done(await f()); } catch (e) { setError(e instanceof ApiError ? e : new ApiError(0, "Sign-in failed.", null)); } finally { setBusy(null); }
  };
  const submit = (e: FormEvent) => {
    e.preventDefault();
    void run("password", () => api<Session>("/auth/login", { method: "POST", json: { email, password } }));
  };

  return (
    <main className="flex min-h-screen items-center justify-center bg-slate-100 px-4">
      <div className="w-full max-w-[440px]">
        <div className="mb-6 flex items-center gap-3">
          <img src="/favicon.svg" alt="" className="h-9 w-9" />
          <div><h1 className="text-[22px] font-semibold leading-tight">Tollgate</h1><p className="text-slate-600">AI gateway console</p></div>
        </div>
        {expired && <Banner tone="amber" title="Your session has ended">Sign in again to return to the screen you were on.</Banner>}
        {reset && !error && <Banner tone="indigo" title="Password changed">Every session of the account was signed out. Sign in with the new password.</Banner>}
        {error && (
          <Banner tone="red" title={error.status === 423 ? "Account locked" : error.status === 403 ? "Account disabled" : "Sign-in failed"}>
            <p>{error.message}</p>
            {error.requestId && <p className="mt-1 text-[13px]">Request id <CopyText value={error.requestId} /></p>}
          </Banner>
        )}
        <section className="rounded-xl border border-slate-200 bg-white p-6">
          <h2 className="mb-4 text-[17px] font-semibold">Sign in</h2>
          <form onSubmit={submit} noValidate>
            <Field label="Email">{(id) => <input id={id} type="email" autoComplete="username" className={fieldClass} value={email} onChange={(e) => setEmail(e.target.value)} required />}</Field>
            <Field label="Password">{(id) => <input id={id} type="password" autoComplete="current-password" className={fieldClass} value={password} onChange={(e) => setPassword(e.target.value)} required />}</Field>
            <Button type="submit" variant="primary" className="w-full" busy={busy === "password"} disabled={!email || !password}>Sign in</Button>
          </form>
          <p className="mt-4 flex flex-wrap justify-between gap-2 text-[13px]">
            <Link className="text-brand underline" to="/forgot-password">Forgot your password?</Link>
            <Link className="text-brand underline" to="/activate">I have an invitation code</Link>
          </p>
          {demo.data?.enabled && (
            <div className="mt-6 border-t border-slate-200 pt-5">
              <h3 className="font-semibold">Demonstration</h3>
              <p className="mb-3 text-[13px] text-slate-600">Sign in as the demonstration user of a role. Data is synthetic; the provider is simulated.</p>
              <div className="flex flex-col gap-2">
                {ROLES.map((r) => (
                  <button key={r.role} type="button" disabled={!!busy} onClick={() => void run(r.role, () => demoSignIn(r.role))}
                    className="flex items-center justify-between rounded-lg border border-slate-300 px-4 py-2.5 text-left hover:border-brand hover:bg-brand-50 disabled:opacity-60">
                    <span><span className="block font-medium">{r.label}<span className="font-normal text-slate-600"> · {r.who}</span></span><span className="text-[12.5px] text-slate-600">{r.sees}</span></span>
                    <span aria-hidden className="text-slate-500">{busy === r.role ? "…" : "→"}</span>
                  </button>
                ))}
              </div>
            </div>
          )}
        </section>
      </div>
    </main>
  );
}

/** Only paths inside the console; never an address elsewhere. */
function safeNext(next: string | null) {
  return next && next.startsWith("/") && !next.startsWith("//") && !next.startsWith("/sign-in") ? next : "/";
}
