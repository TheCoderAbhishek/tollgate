import type { ReactNode } from "react";
import { Navigate, Route, Routes, useLocation } from "react-router";
import { SessionProvider, useSession, type Capability } from "./session";
import { Shell } from "./components/Shell";
import { Empty, Loading, ToastProvider } from "./components/ui";
import { SignIn } from "./pages/SignIn";
import { ActivatePage, ForgotPasswordPage, ResetPasswordPage } from "./pages/Account";
import { UsersPage } from "./pages/Users";
import { OverviewPage } from "./pages/Overview";
import { KeysPage } from "./pages/Keys";
import { ApplicationPage } from "./pages/Application";
import { RequestLogPage } from "./pages/RequestLog";
import { RequestViewPage } from "./pages/RequestView";
import { GuardrailsPage } from "./pages/Guardrails";
import { PoliciesPage } from "./pages/Policies";
import { AuditPage } from "./pages/Audit";
import { BenchmarkPage } from "./pages/Benchmark";

function RequireSession({ children }: { children: ReactNode }) {
  const { session, ended, ready } = useSession();
  const location = useLocation();
  if (!ready) return <div className="flex min-h-screen items-center justify-center"><Loading label="Opening the console" /></div>;
  if (!session) return <Navigate to={`/sign-in?${ended ? "expired=1&" : ""}next=${encodeURIComponent(location.pathname + location.search)}`} replace />;
  return children;
}

function RequireCapability({ needs, children }: { needs: Capability; children: ReactNode }) {
  const { can } = useSession();
  return can(needs) ? children : <Empty title="Your role cannot open this screen">Ask an administrator if you need it.</Empty>;
}

export function App() {
  return (
    <SessionProvider>
      <ToastProvider>
        <Routes>
          <Route path="/sign-in" element={<SignIn />} />
          <Route path="/activate" element={<ActivatePage />} />
          <Route path="/forgot-password" element={<ForgotPasswordPage />} />
          <Route path="/reset-password" element={<ResetPasswordPage />} />
          <Route element={<RequireSession><Shell /></RequireSession>}>
            <Route index element={<OverviewPage />} />
            <Route path="keys" element={<RequireCapability needs="viewKeys"><KeysPage /></RequireCapability>} />
            <Route path="applications/:id" element={<RequireCapability needs="viewKeys"><ApplicationPage /></RequireCapability>} />
            <Route path="requests" element={<RequestLogPage />} />
            <Route path="requests/:id" element={<RequestViewPage />} />
            <Route path="guardrails" element={<RequireCapability needs="viewAudit"><GuardrailsPage /></RequireCapability>} />
            <Route path="policies" element={<RequireCapability needs="manageGuardrails"><PoliciesPage /></RequireCapability>} />
            <Route path="policies/:id" element={<RequireCapability needs="manageGuardrails"><PoliciesPage /></RequireCapability>} />
            <Route path="audit" element={<RequireCapability needs="viewAudit"><AuditPage /></RequireCapability>} />
            <Route path="benchmark" element={<BenchmarkPage />} />
            <Route path="users" element={<RequireCapability needs="manageUsers"><UsersPage /></RequireCapability>} />
            <Route path="*" element={<Empty title="This page does not exist">Use the navigation on the left.</Empty>} />
          </Route>
        </Routes>
      </ToastProvider>
    </SessionProvider>
  );
}
