import { Fragment, useEffect, useState, type FormEvent, type ReactNode } from "react";
import { Link, useNavigate } from "react-router";
import { api, ApiError, type Session } from "../api";
import { useSession } from "../session";
import { Banner, Button, CopyText, Field, fieldClass } from "../components/ui";

// Invitation and password reset (D-60). An emailed link carries its token after "#", which the browser never sends to a
// server; the screen reads it once and removes it from the address bar and history. The emailed code works instead.

const MIN_PASSWORD = 12;

/** The page frame of the screens before sign-in. */
export function AuthFrame({ title, children, banner }: { title: string; children: ReactNode; banner?: ReactNode }) {
  return (
    <main className="flex min-h-screen items-center justify-center bg-slate-100 px-4 py-8">
      <div className="w-full max-w-[440px]">
        <div className="mb-6 flex items-center gap-3">
          <img src="/favicon.svg" alt="" className="h-9 w-9" />
          <div><p className="text-[22px] font-semibold leading-tight">Tollgate</p><p className="text-slate-600">AI gateway console</p></div>
        </div>
        {banner}
        <section className="rounded-xl border border-slate-200 bg-white p-6">
          <h1 className="mb-4 text-[17px] font-semibold">{title}</h1>
          {children}
        </section>
      </div>
    </main>
  );
}

/** The token of an emailed link, read once from the fragment, which is then dropped from the address bar. */
/**
 * Starts the page afresh when a link arrives while it is already open (a pasted link only changes the fragment, which
 * does not reload the page), so the new token is read and taken out of the address bar like on a first load.
 */
function LinkTokenBoundary({ children }: { children: ReactNode }) {
  const [generation, setGeneration] = useState(0);
  useEffect(() => {
    const onHash = () => { if (new URLSearchParams(window.location.hash.slice(1)).get("token")) setGeneration((g) => g + 1); };
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);
  return <Fragment key={generation}>{children}</Fragment>;
}

function useLinkToken() {
  const [token] = useState(() => new URLSearchParams(window.location.hash.slice(1)).get("token"));
  useEffect(() => {
    if (window.location.hash) window.history.replaceState(window.history.state, "", window.location.pathname + window.location.search);
  }, []);
  return token;
}

function ProblemBanner({ error, title }: { error: ApiError | null; title: string }) {
  if (!error) return null;
  return (
    <Banner tone="red" title={title}>
      <p>{error.message}</p>
      {error.requestId && <p className="mt-1 text-[13px]">Request id <CopyText value={error.requestId} /></p>}
    </Banner>
  );
}

/** Password and confirmation, checked before sending; the gateway checks the rest (common passwords, the address). */
function PasswordFields({ password, confirm, onPassword, onConfirm, serverError, label = "Password" }: {
  password: string; confirm: string; onPassword: (v: string) => void; onConfirm: (v: string) => void; serverError?: string; label?: string;
}) {
  const short = password.length > 0 && password.length < MIN_PASSWORD;
  const mismatch = confirm.length > 0 && confirm !== password;
  return (
    <>
      <Field label={label} hint={`At least ${MIN_PASSWORD} characters. A few unrelated words make a strong password.`}
        error={serverError ?? (short ? `Use at least ${MIN_PASSWORD} characters.` : undefined)}>
        {(id) => <input id={id} type="password" autoComplete="new-password" className={fieldClass} value={password} onChange={(e) => onPassword(e.target.value)} maxLength={128} required />}
      </Field>
      <Field label="Repeat the password" error={mismatch ? "The two passwords differ." : undefined}>
        {(id) => <input id={id} type="password" autoComplete="new-password" className={fieldClass} value={confirm} onChange={(e) => onConfirm(e.target.value)} maxLength={128} required />}
      </Field>
    </>
  );
}

const passwordReady = (p: string, c: string) => p.length >= MIN_PASSWORD && p === c;

function CodeFields({ email, code, onEmail, onCode }: { email: string; code: string; onEmail: (v: string) => void; onCode: (v: string) => void }) {
  return (
    <>
      <Field label="Email">{(id) => <input id={id} type="email" autoComplete="username" className={fieldClass} value={email} onChange={(e) => onEmail(e.target.value)} required />}</Field>
      <Field label="Code from the email" hint="Six digits.">
        {(id) => <input id={id} inputMode="numeric" autoComplete="one-time-code" className={`${fieldClass} font-mono tracking-[4px]`} value={code}
          onChange={(e) => onCode(e.target.value.replace(/\D/g, "").slice(0, 6))} required />}
      </Field>
    </>
  );
}

interface Invitation { email: string; name: string; role: string; expiresAt: string }

/** Accept an invitation: prove the address with the link or the code, choose a password, and arrive signed in. */
export function ActivatePage() {
  return <LinkTokenBoundary><ActivateForm /></LinkTokenBoundary>;
}

function ActivateForm() {
  const linkToken = useLinkToken();
  const { signIn } = useSession();
  const navigate = useNavigate();
  const [token, setToken] = useState(linkToken);
  const [invitation, setInvitation] = useState<Invitation | null>(null);
  const [checking, setChecking] = useState(!!linkToken);
  const [linkError, setLinkError] = useState<ApiError | null>(null);
  const [email, setEmail] = useState("");
  const [code, setCode] = useState("");
  const [name, setName] = useState("");
  const [password, setPassword] = useState("");
  const [confirm, setConfirm] = useState("");
  const [error, setError] = useState<ApiError | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (!linkToken) return;
    api<Invitation>("/auth/tokens/inspect", { method: "POST", json: { purpose: "invitation", token: linkToken } })
      .then((i) => { setInvitation(i); setName(i.name); })
      .catch((e) => { setLinkError(e instanceof ApiError ? e : null); setToken(null); })
      .finally(() => setChecking(false));
  }, [linkToken]);

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const proof = token ? { token } : { email, code };
      const s = await api<Session>("/auth/invitation/accept", { method: "POST", json: { ...proof, password, name: name.trim() || undefined } });
      signIn(s);
      navigate("/", { replace: true });
    } catch (err) {
      setError(err instanceof ApiError ? err : new ApiError(0, "The invitation could not be accepted.", null));
    } finally {
      setBusy(false);
    }
  };

  const passwordError = error?.fields.password?.[0];
  const ready = passwordReady(password, confirm) && (token ? true : email.includes("@") && code.length === 6);
  return (
    <AuthFrame title="Accept your invitation" banner={<>
      {linkError && <Banner tone="amber" title="This link cannot be used">{linkError.message} Enter the code from the email instead, or ask an administrator to send the invitation again.</Banner>}
      {!passwordError && <ProblemBanner error={error} title="The invitation could not be accepted" />}
    </>}>
      {checking ? <p className="text-slate-600">Checking the link…</p> : (
        <form onSubmit={submit} noValidate>
          {invitation
            ? <p className="mb-4 text-slate-700">Choose a password for <strong>{invitation.email}</strong>. You were invited as {invitation.role}.</p>
            : <p className="mb-4 text-slate-700">Enter your email address and the six-digit code from the invitation email.</p>}
          {!token && <CodeFields email={email} code={code} onEmail={setEmail} onCode={setCode} />}
          <Field label="Your name" hint="As colleagues will see it in the audit trail.">
            {(id) => <input id={id} autoComplete="name" className={fieldClass} value={name} onChange={(e) => setName(e.target.value)} maxLength={120} />}
          </Field>
          <PasswordFields password={password} confirm={confirm} onPassword={setPassword} onConfirm={setConfirm} serverError={passwordError} />
          <Button type="submit" variant="primary" className="w-full" busy={busy} disabled={!ready}>Set password and sign in</Button>
        </form>
      )}
      <p className="mt-5 text-[13px] text-slate-600">Already have an account? <Link className="text-brand underline" to="/sign-in">Sign in</Link></p>
    </AuthFrame>
  );
}

/** Ask for a reset email. The answer is the same whether or not the address has an account. */
export function ForgotPasswordPage() {
  const [email, setEmail] = useState("");
  const [sent, setSent] = useState<string | null>(null);
  const [error, setError] = useState<ApiError | null>(null);
  const [busy, setBusy] = useState(false);

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const r = await api<{ message: string }>("/auth/password/forgot", { method: "POST", json: { email } });
      setSent(r.message);
    } catch (err) {
      setError(err instanceof ApiError ? err : new ApiError(0, "The request could not be sent.", null));
    } finally {
      setBusy(false);
    }
  };

  return (
    <AuthFrame title="Reset your password" banner={<ProblemBanner error={error} title="The request was not accepted" />}>
      {sent ? (
        <div role="status">
          <p className="mb-3 text-slate-700">{sent}</p>
          <p className="mb-5 text-[13px] text-slate-600">The link and the code work for 30 minutes. Check the spam folder if nothing arrives.</p>
          <Link className="text-brand underline" to="/reset-password">I have a code</Link>
        </div>
      ) : (
        <form onSubmit={submit} noValidate>
          <p className="mb-4 text-slate-700">Enter the email address of your account. We will send a link and a code to choose a new password.</p>
          <Field label="Email">{(id) => <input id={id} type="email" autoComplete="username" className={fieldClass} value={email} onChange={(e) => setEmail(e.target.value)} required />}</Field>
          <Button type="submit" variant="primary" className="w-full" busy={busy} disabled={!email.includes("@")}>Send reset email</Button>
        </form>
      )}
      <p className="mt-5 text-[13px] text-slate-600"><Link className="text-brand underline" to="/sign-in">Back to sign-in</Link></p>
    </AuthFrame>
  );
}

/** Choose a new password with the link or the code. Every session of the account ends; then sign in again. */
export function ResetPasswordPage() {
  return <LinkTokenBoundary><ResetForm /></LinkTokenBoundary>;
}

function ResetForm() {
  const token = useLinkToken();
  const navigate = useNavigate();
  const [email, setEmail] = useState("");
  const [code, setCode] = useState("");
  const [password, setPassword] = useState("");
  const [confirm, setConfirm] = useState("");
  const [error, setError] = useState<ApiError | null>(null);
  const [busy, setBusy] = useState(false);

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await api<void>("/auth/password/reset", { method: "POST", json: { ...(token ? { token } : { email, code }), password } });
      navigate("/sign-in?reset=1", { replace: true });
    } catch (err) {
      setError(err instanceof ApiError ? err : new ApiError(0, "The password could not be changed.", null));
    } finally {
      setBusy(false);
    }
  };

  const passwordError = error?.fields.password?.[0];
  const ready = passwordReady(password, confirm) && (token ? true : email.includes("@") && code.length === 6);
  return (
    <AuthFrame title="Choose a new password" banner={!passwordError && <ProblemBanner error={error} title="The password was not changed" />}>
      <form onSubmit={submit} noValidate>
        <p className="mb-4 text-slate-700">
          {token ? "Choose a new password for your account." : "Enter your email address and the six-digit code from the reset email."}
          {" "}Every signed-in session of the account will end.
        </p>
        {!token && <CodeFields email={email} code={code} onEmail={setEmail} onCode={setCode} />}
        <PasswordFields password={password} confirm={confirm} onPassword={setPassword} onConfirm={setConfirm} serverError={passwordError} label="New password" />
        <Button type="submit" variant="primary" className="w-full" busy={busy} disabled={!ready}>Change password</Button>
      </form>
      <p className="mt-5 text-[13px] text-slate-600">
        <Link className="text-brand underline" to="/forgot-password">Send a new email</Link>
        <span className="mx-2 text-slate-400">·</span>
        <Link className="text-brand underline" to="/sign-in">Back to sign-in</Link>
      </p>
    </AuthFrame>
  );
}
