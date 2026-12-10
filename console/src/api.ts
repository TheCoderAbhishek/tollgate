// The admin API client (D-60). The access token lives only in this module's memory, never in storage a script could read
// later; the session itself is an HttpOnly, SameSite=Strict refresh cookie that the gateway rotates on every refresh. A
// reload or a new tab gets a fresh access token from the cookie. The gateway serves the console and the API from one
// origin, so no CORS is involved.

export type Role = "administrator" | "finance" | "security";
export interface ConsoleUser { id: string; email: string; name: string; role: Role; demo: boolean }
export interface Session { accessToken: string; expiresAt: string; user: ConsoleUser }

let current: Session | null = null;
let listener: (s: Session | null) => void = () => {};

export function getSession() { return current; }
export function setSession(s: Session | null) { current = s; listener(s); }
export function onSessionChange(f: (s: Session | null) => void) { listener = f; }

/** Sent with every call: the gateway requires it where it reads the session cookie (a second guard against CSRF). */
const CONSOLE_HEADER = { "X-Tollgate-Console": "1" };

let refreshing: Promise<Session | null> | null = null;

/** A new access token from the session cookie; null when the session has ended. Concurrent callers share one request. */
export function refreshSession(): Promise<Session | null> {
  refreshing ??= (async () => {
    try {
      const res = await fetch("/admin/v1/auth/refresh", { method: "POST", headers: { ...CONSOLE_HEADER, Accept: "application/json" }, credentials: "same-origin" });
      const s = res.ok ? ((await res.json()) as Session) : null;
      setSession(s);
      return s;
    } catch {
      return current; // offline: keep what we have; the next call reports the network error
    } finally {
      refreshing = null;
    }
  })();
  return refreshing;
}

/** Ends the session on the gateway and clears the cookie. */
export async function endSession() {
  try {
    await fetch("/admin/v1/auth/logout", { method: "POST", headers: CONSOLE_HEADER, credentials: "same-origin" });
  } finally {
    setSession(null);
  }
}

const expiresSoon = (s: Session) => new Date(s.expiresAt).getTime() - Date.now() < 30_000;

/** An error of the admin API in plain language, with the identifier to quote when asking for help. */
export class ApiError extends Error {
  constructor(
    public status: number,
    message: string,
    public requestId: string | null,
    public fields: Record<string, string[]> = {},
  ) {
    super(message);
  }
}

let onUnauthorized: () => void = () => {};
export function setUnauthorizedHandler(h: () => void) { onUnauthorized = h; }

export async function api<T>(path: string, init: RequestInit & { json?: unknown } = {}): Promise<T> {
  const isAuth = path.startsWith("/auth/");
  let session = getSession();
  // an access token about to expire is renewed first, so a screen never fails on a token that ran out
  if (session && !isAuth && expiresSoon(session)) session = await refreshSession();
  const send = (s: Session | null) => {
    const headers = new Headers(init.headers);
    headers.set("Accept", "application/json");
    headers.set("X-Tollgate-Console", "1");
    if (s && !isAuth) headers.set("Authorization", `Bearer ${s.accessToken}`);
    let body = init.body;
    if (init.json !== undefined) {
      headers.set("Content-Type", "application/json");
      body = JSON.stringify(init.json);
    }
    return fetch(`/admin/v1${path}`, { ...init, headers, body, credentials: "same-origin" });
  };
  let res: Response;
  try {
    res = await send(session);
    // the session may have been renewed by another tab, or the gateway restarted with a new signing key: try once more
    if (res.status === 401 && !isAuth && session) {
      const renewed = await refreshSession();
      if (renewed) res = await send(renewed);
    }
  } catch {
    throw new ApiError(0, "The gateway cannot be reached. Check your connection and try again.", null);
  }
  if (res.status === 401 && !isAuth) {
    onUnauthorized();
    throw new ApiError(401, "Your session has ended. Sign in again.", null);
  }
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  const data = text ? safeJson(text) : null;
  if (!res.ok) {
    const p = (data ?? {}) as { title?: string; detail?: string; traceId?: string; errors?: Record<string, string[]> };
    const fields = p.errors ?? {};
    const first = Object.values(fields)[0]?.[0];
    const message = p.detail ?? first ?? p.title ?? defaultMessage(res.status);
    throw new ApiError(res.status, message, p.traceId ?? res.headers.get("x-tollgate-request-id"), fields);
  }
  return data as T;
}

function safeJson(text: string): unknown {
  try { return JSON.parse(text); } catch { return null; }
}

function defaultMessage(status: number) {
  if (status === 403) return "Your role cannot do this.";
  if (status === 404) return "This item no longer exists.";
  if (status === 429) return "Too many requests. Wait a moment and try again.";
  if (status >= 500) return "The gateway could not complete this. Try again; if it keeps failing, quote the request id.";
  return "The request was not accepted.";
}

export function qs(params: Record<string, string | number | null | undefined>) {
  const p = new URLSearchParams();
  for (const [k, v] of Object.entries(params)) if (v !== undefined && v !== null && v !== "") p.set(k, String(v));
  const s = p.toString();
  return s ? `?${s}` : "";
}

// ---- shapes of the admin API ----
export interface Paged<T> { items: T[]; page: number; pageSize: number; total: number }
export interface NamedRef { id: string; name: string }

export interface BudgetUse { id: string; limitUsd: string; mode: "hard" | "soft"; warnAtPct: number; spentUsd: string; usedPct: number }
export type AppStatus = "active" | "near_limit" | "over_budget" | "no_active_key";
export interface ApplicationSummary {
  id: string; name: string; team: NamedRef; policy: NamedRef;
  limits: { requestsPerMinute: number; tokensPerMinute: number; maxConcurrent: number };
  activeKeys: number; keyPrefix: string | null; budget: BudgetUse | null; status: AppStatus; lastUsedAt: string | null;
}
export interface ApplicationSummaries { periodStart: string; resetsAt: string; items: ApplicationSummary[]; counts: Record<string, number> }

export interface TeamSpend { id: string; name: string; spentUsd: string; budgetUsd: string | null; usedPct: number | null }
export interface Overview {
  periodStart: string; resetsAt: string; teamId: string | null; spentUsd: string; budgetUsd: string; usedPct: number;
  requests: number; completed: number; rejected: number; blocked: number; redacted: number; flagged: number; guardrailErrors: number; budgetRefused: number;
  teams: TeamSpend[]; applications: ApplicationSummary[];
}

export interface Team { id: string; name: string; costCentre: string | null; applications: number }
export interface ApplicationView { id: string; name: string; description: string | null; team: NamedRef; policy: NamedRef; activeKeys: number; createdAt: string }
export type KeyStatus = "active" | "expired" | "revoked";
export interface KeyView {
  id: string; name: string; prefix: string; status: KeyStatus; createdAt: string; rotatedAt: string | null;
  expiresAt: string | null; revokedAt: string | null; lastUsedAt: string | null;
}
export interface IssuedKey { id: string; applicationId: string; name: string; prefix: string; secret: string; expiresAt: string | null; note: string }
export interface BudgetItem {
  id: string; scope: "team" | "application"; scopeId: string; scopeName: string; limitUsd: string; mode: "hard" | "soft"; warnAtPct: number;
  spentUsd: string; reservedUsd: string; usedPct: number; periodStart: string; resetsAt: string; updatedAt: string;
}

export interface RequestItem {
  id: string; createdAt: string; applicationId: string | null; application: string | null; teamId: string | null; team: string | null;
  modelAlias: string | null; provider: string | null; model: string | null; outcome: string; httpStatus: number;
  inputTokens: number; outputTokens: number; usageEstimated: boolean; costUsd: string; latencyMs: number; addedMs: number | null;
  fallbackCount: number; guardrails: string[];
}
export interface GuardrailEvent {
  id: string; createdAt: string; requestId: string; teamId: string | null; applicationId: string | null; application: string | null;
  guardrail: "secrets" | "pii" | "injection"; action: "replaced" | "flagged" | "blocked" | "error"; mode: string;
  score: number | null; threshold: number | null; details: Record<string, unknown> | null;
}
export interface Attempt { provider: string; model: string; result: "served" | "failed" | "skipped" | "abandoned"; reason?: string; providerStatus?: number; startMs: number; ms: number }
export interface RequestDetail {
  id: string; createdAt: string; application: NamedRef | null; team: NamedRef | null; key: { id: string; name: string; prefix: string } | null;
  policy: { id: string; name: string; storeExcerpt: boolean; secrets: string; pii: string; injection: string; injectionThreshold: number } | null;
  modelAlias: string | null; provider: string | null; model: string | null; outcome: string; httpStatus: number;
  inputTokens: number; outputTokens: number; usageEstimated: boolean; costUsd: string;
  price: { provider: string; model: string; inputPerMTok: string; outputPerMTok: string; effectiveFrom: string } | null;
  timings: { latencyMs: number; admitMs: number | null; guardMs: number | null; ttfbMs: number | null; upstreamMs: number | null; addedMs: number | null };
  fallbackCount: number; attempts: Attempt[] | null; promptHash: string | null; promptChars: number; excerpt: string | null; traceId: string | null;
  guardrailEvents: GuardrailEvent[]; budget: { limitUsd: string; spentUsd: string; remainingUsd: string; mode: string } | null;
}

export interface AuditItem {
  id: string; createdAt: string; actorId: string | null; actorLabel: string; actorRole: string | null; action: string;
  targetType: string | null; targetId: string | null; targetLabel: string | null;
  before: Record<string, unknown> | null; after: Record<string, unknown> | null; reason: string | null; sourceIp: string | null;
}

export type GuardrailMode = "off" | "shadow" | "enforce";
export interface PolicyItem {
  id: string; name: string; description: string | null; allowedModels: string[];
  limits: { requestsPerMinute: number; tokensPerMinute: number; maxConcurrent: number; maxOutputTokens: number };
  guardrails: {
    secrets: { mode: GuardrailMode; action: "replace" | "block"; onError: "closed" | "open" };
    pii: { mode: GuardrailMode; entities: string[]; onError: "closed" | "open" };
    injection: { mode: GuardrailMode; threshold: number; onError: "closed" | "open" };
  };
  logging: { storeExcerpt: boolean };
  version: number; updatedAt: string; applications: string[];
}

export type UserStatus = "invited" | "active" | "disabled";
export interface UserItem {
  id: string; email: string; name: string; role: Role; status: UserStatus; demo: boolean; createdAt: string; lastSignInAt: string | null;
  lockedUntil: string | null; openSessions: number; invitationEmail: "pending" | "sent" | "failed" | null;
}
