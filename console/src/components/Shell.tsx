import { useEffect, useRef, useState } from "react";
import { NavLink, Outlet, useLocation } from "react-router";
import { useSession, type Capability } from "../session";
import { ROLE_LABEL } from "../format";

const NAV: { to: string; label: string; icon: string; needs?: Capability }[] = [
  { to: "/", label: "Overview", icon: "M4 4h6v6H4zM14 4h6v6h-6zM4 14h6v6H4zM14 14h6v6h-6z" },
  { to: "/keys", label: "Keys & budgets", icon: "M14.5 9.5a4 4 0 1 1-5.66 5.66 4 4 0 0 1 5.66-5.66zM14.5 9.5 20 4m-3 3 2 2", needs: "viewKeys" },
  { to: "/requests", label: "Request log", icon: "M8 6h12M8 12h12M8 18h12M4 6h.01M4 12h.01M4 18h.01" },
  { to: "/guardrails", label: "Guardrails", icon: "M12 3l8 3v6c0 5-3.4 8.3-8 9.5C7.4 20.3 4 17 4 12V6l8-3z", needs: "viewAudit" },
  { to: "/policies", label: "Policies", icon: "M6 4v16M12 4v16M18 4v16M4 9h4M10 15h4M16 7h4", needs: "manageGuardrails" },
  { to: "/audit", label: "Audit", icon: "M12 8v4l3 2M4 12a8 8 0 1 0 2.3-5.6M4 4v4h4", needs: "viewAudit" },
  { to: "/benchmark", label: "Benchmark", icon: "M5 17a7 7 0 1 1 14 0M12 17l3-5" },
  { to: "/users", label: "Users", icon: "M16 19v-1a4 4 0 0 0-4-4H7a4 4 0 0 0-4 4v1M9.5 10a3 3 0 1 0 0-6 3 3 0 0 0 0 6zM21 19v-1a4 4 0 0 0-3-3.9M15.5 4.1a3 3 0 0 1 0 5.8", needs: "manageUsers" },
];

/** The rail: fixed on the left from 1024 px (PRD layout); below that, a top bar opens the same content as a drawer. */
export function Shell() {
  const [open, setOpen] = useState(false);
  const location = useLocation();
  const menuButton = useRef<HTMLButtonElement>(null);
  const closeButton = useRef<HTMLButtonElement>(null);
  const wasOpen = useRef(false);

  useEffect(() => { setOpen(false); }, [location.pathname, location.search]);
  useEffect(() => {
    if (open) {
      closeButton.current?.focus();
      const onKey = (e: KeyboardEvent) => {
        if (e.key === "Escape") { setOpen(false); return; }
        if (e.key !== "Tab") return;
        // keep focus inside the drawer while it is open (it is modal)
        const items = [...document.querySelectorAll<HTMLElement>("#nav-drawer a, #nav-drawer button")];
        const first = items[0], last = items[items.length - 1];
        if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last?.focus(); }
        else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first?.focus(); }
      };
      document.addEventListener("keydown", onKey);
      return () => document.removeEventListener("keydown", onKey);
    }
    if (wasOpen.current) menuButton.current?.focus();
  }, [open]);
  useEffect(() => { wasOpen.current = open; }, [open]);

  return (
    <div className="min-h-screen lg:flex">
      <a href="#main" className="sr-only focus:not-sr-only focus:fixed focus:top-2 focus:left-2 focus:z-50 focus:rounded focus:bg-white focus:px-3 focus:py-2">Skip to content</a>
      <header className="sticky top-0 z-30 flex h-14 items-center gap-3 bg-rail px-4 text-slate-200 lg:hidden">
        <button ref={menuButton} type="button" onClick={() => setOpen(true)} aria-label="Open navigation" aria-expanded={open} aria-controls="nav-drawer"
          className="-ml-1 rounded p-1.5 text-slate-200 hover:bg-rail-active hover:text-white">
          <svg viewBox="0 0 24 24" className="h-5 w-5" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden><path d="M4 6h16M4 12h16M4 18h16" /></svg>
        </button>
        <Brand />
      </header>
      <aside className="fixed inset-y-0 left-0 hidden w-[176px] flex-col bg-rail text-slate-200 lg:flex">
        <div className="px-4 pt-5 pb-6"><Brand /></div>
        <RailContent />
      </aside>
      {open && (
        <div className="fixed inset-0 z-40 lg:hidden">
          <div className="absolute inset-0 bg-slate-900/40" onClick={() => setOpen(false)} aria-hidden />
          <aside id="nav-drawer" role="dialog" aria-modal="true" aria-label="Navigation" className="absolute inset-y-0 left-0 flex w-[248px] max-w-[85vw] flex-col bg-rail text-slate-200 shadow-2xl">
            <div className="flex items-center justify-between px-4 pt-4 pb-5">
              <Brand />
              <button ref={closeButton} type="button" onClick={() => setOpen(false)} aria-label="Close navigation" className="rounded p-1.5 text-slate-300 hover:bg-rail-active hover:text-white">
                <svg viewBox="0 0 24 24" className="h-5 w-5" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden><path d="M6 6l12 12M18 6 6 18" /></svg>
              </button>
            </div>
            <RailContent />
          </aside>
        </div>
      )}
      <main id="main" className="min-w-0 flex-1 px-4 py-5 sm:px-6 sm:py-7 lg:ml-[176px]">
        <div className="mx-auto max-w-[1440px]"><Outlet /></div>
      </main>
    </div>
  );
}

function Brand() {
  return (
    <div className="flex items-center gap-2.5">
      <img src="/favicon.svg" alt="" className="h-7 w-7" />
      <div className="leading-tight">
        <p className="text-[15px] font-semibold text-white">Tollgate</p>
        <p className="text-[11.5px] text-slate-400">AI gateway console</p>
      </div>
    </div>
  );
}

function RailContent() {
  const { session, signOut, can } = useSession();
  const user = session!.user;
  const initials = user.name.split(" ").map((p) => p[0]).join("").slice(0, 2);
  return (
    <>
      <nav aria-label="Main" className="flex flex-col gap-0.5 px-2">
        {NAV.filter((n) => !n.needs || can(n.needs)).map((n) => (
          <NavLink key={n.to} to={n.to} end={n.to === "/"}
            className={({ isActive }) => `flex items-center gap-2.5 rounded-md px-2.5 py-2 text-[14px] ${isActive ? "bg-rail-active font-medium text-white shadow-[inset_3px_0_0_#818cf8]" : "text-slate-300 hover:bg-rail-active/60 hover:text-white"}`}>
            <svg viewBox="0 0 24 24" className="h-4 w-4 shrink-0" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden><path d={n.icon} /></svg>
            {n.label}
          </NavLink>
        ))}
      </nav>
      <div className="mt-auto px-2 pb-3">
        {user.demo && (
          <div className="mb-3 rounded-md bg-rail-active px-3 py-2 text-[12px] leading-snug">
            <p className="flex items-center gap-1.5 font-medium text-white"><span className="h-1.5 w-1.5 rounded-full bg-green-400" aria-hidden />Demo environment</p>
            <p className="text-slate-400">Simulated provider</p>
          </div>
        )}
        <div className="flex items-center gap-2 px-1">
          <span className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full bg-brand text-[12px] font-semibold text-white" aria-hidden>{initials}</span>
          <div className="min-w-0 flex-1 leading-tight">
            <p className="truncate text-[13px] text-white" title={user.name}>{user.name}</p>
            <p className="text-[11.5px] text-slate-400">{ROLE_LABEL[user.role]}</p>
          </div>
          <button type="button" onClick={() => void signOut()} aria-label="Sign out" title="Sign out" className="rounded p-1 text-slate-300 hover:bg-rail-active hover:text-white">
            <svg viewBox="0 0 24 24" className="h-4 w-4" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden><path d="M15 4h3a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-3M10 16l-4-4 4-4M6 12h10" /></svg>
          </button>
        </div>
      </div>
    </>
  );
}
