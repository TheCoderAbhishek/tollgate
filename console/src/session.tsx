import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from "react";
import { useNavigate } from "react-router";
import { useQueryClient } from "@tanstack/react-query";
import { api, endSession, onSessionChange, refreshSession, setSession as storeSession, setUnauthorizedHandler, type Role, type Session } from "./api";

interface SessionContext {
  session: Session | null;
  /** False until the console has asked the gateway whether the session cookie still holds a session. */
  ready: boolean;
  /** True when the session ended because it expired or was ended elsewhere, not because the user signed out. */
  ended: boolean;
  signIn: (s: Session) => void;
  signOut: () => Promise<void>;
  can: (capability: Capability) => boolean;
}

/** What each role may see or do in the console; the admin API enforces the same rules (PRD section 15, D-60). */
export type Capability = "viewKeys" | "manageKeys" | "manageBudgets" | "manageLimits" | "manageGuardrails" | "viewAudit" | "manageUsers";
const CAPABILITIES: Record<Capability, Role[]> = {
  viewKeys: ["administrator", "finance"],
  manageKeys: ["administrator"],
  manageBudgets: ["administrator", "finance"],
  manageLimits: ["administrator"],
  manageGuardrails: ["administrator", "security"],
  viewAudit: ["administrator", "security"],
  manageUsers: ["administrator"],
};

const Ctx = createContext<SessionContext | null>(null);

export function SessionProvider({ children }: { children: ReactNode }) {
  const [session, setSession] = useState<Session | null>(null);
  const [ready, setReady] = useState(false);
  const [ended, setEnded] = useState(false);
  const navigate = useNavigate();
  const queries = useQueryClient();

  // the api module owns the token; mirror it here so screens re-render when it is renewed or dropped
  useEffect(() => onSessionChange(setSession), []);

  // a reload or a new tab: the access token is gone, the session cookie may still hold a session
  useEffect(() => {
    let live = true;
    void refreshSession().finally(() => { if (live) setReady(true); });
    return () => { live = false; };
  }, []);

  const signIn = useCallback((s: Session) => { setEnded(false); storeSession(s); }, []);
  const signOut = useCallback(async () => {
    await endSession();
    queries.clear();
    navigate("/sign-in", { replace: true });
  }, [navigate, queries]);

  // An ended session returns to sign-in, and afterwards to the same screen (PRD states table). The route guard does
  // the redirect from the screen being shown: a navigation here would run as a transition, after the guard's.
  const end = useCallback(() => {
    setEnded(true);
    storeSession(null);
    queries.clear();
  }, [queries]);
  useEffect(() => setUnauthorizedHandler(end), [end]);

  const value = useMemo<SessionContext>(() => ({
    session,
    ready,
    ended,
    signIn,
    signOut,
    can: (c) => !!session && CAPABILITIES[c].includes(session.user.role),
  }), [session, ready, ended, signIn, signOut]);
  return <Ctx.Provider value={value}>{children}</Ctx.Provider>;
}

export function useSession() {
  const c = useContext(Ctx);
  if (!c) throw new Error("useSession outside SessionProvider");
  return c;
}

export async function demoSignIn(role: Role) {
  return api<Session>("/auth/demo", { method: "POST", json: { role } });
}
