// Money, tokens, times and identifiers as the PRD prescribes: US dollars with 2 decimals in summaries and 6 for a single
// request, tokens with thousands separators, times in UTC with the zone named.

const usd2 = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD", minimumFractionDigits: 2, maximumFractionDigits: 2 });
const int = new Intl.NumberFormat("en-US");

/** Money from the API's decimal string; 2 decimals unless `exact` (6, for a single request). */
export function money(value: string | number | null | undefined, exact = false) {
  if (value === null || value === undefined || value === "") return "—";
  const n = typeof value === "number" ? value : Number(value);
  if (!exact) return usd2.format(n);
  const s = typeof value === "string" ? Number(value).toFixed(6) : n.toFixed(6);
  return `$${s}`;
}

export const tokens = (n: number | null | undefined) => (n === null || n === undefined ? "—" : int.format(n));
export const count = tokens;
export const pct = (n: number | null | undefined) => (n === null || n === undefined ? "—" : `${Math.round(n)}%`);

const dateTime = new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short", year: "numeric", hour: "2-digit", minute: "2-digit", second: "2-digit", timeZone: "UTC" });
const dateShort = new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit", timeZone: "UTC" });
const dateOnly = new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });
const monthYear = new Intl.DateTimeFormat("en-GB", { month: "long", year: "numeric", timeZone: "UTC" });

const timeOfDay = new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit", second: "2-digit", timeZone: "UTC" });
/** "10 Dec, 07:26:11": for tables whose header names the zone. */
export const stamp = (iso: string) => timeOfDay.format(new Date(iso));
export const when = (iso: string | null | undefined) => (iso ? `${dateTime.format(new Date(iso))} UTC` : "—");
export const whenShort = (iso: string | null | undefined) => (iso ? `${dateShort.format(new Date(iso))} UTC` : "—");
export const day = (iso: string | null | undefined) => (iso ? dateOnly.format(new Date(iso)) : "—");
export const month = (iso: string) => monthYear.format(new Date(iso));

/** "12 s ago", "3 min ago", "2 h ago", or the date after a day. */
export function ago(iso: string | null | undefined, now = Date.now()) {
  if (!iso) return "Never";
  const s = Math.max(0, Math.round((now - new Date(iso).getTime()) / 1000));
  if (s < 60) return `${s} s ago`;
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  return whenShort(iso);
}

export const ms = (n: number | null | undefined) => (n === null || n === undefined ? "—" : `${int.format(n)} ms`);

export const OUTCOME_LABEL: Record<string, string> = {
  completed: "Completed",
  invalid_key: "Invalid key",
  model_not_allowed: "Model not allowed",
  request_too_large: "Too large",
  rate_limited: "Rate limited",
  budget_exceeded: "Over budget",
  blocked: "Blocked",
  guardrail_unavailable: "Guardrail unavailable",
  provider_unavailable: "Provider unavailable",
  provider_error: "Provider error",
  client_disconnected: "Client left",
  invalid_request: "Invalid request",
  gateway_error: "Gateway error",
};

export const ROLE_LABEL = { administrator: "Administrator", finance: "Finance", security: "Security" } as const;
