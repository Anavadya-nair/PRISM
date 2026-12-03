import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter, Navigate, NavLink, Outlet, Route, Routes, useNavigate } from "react-router-dom";
import "./index.css";
import { auth } from "./api";
import { useUser } from "./hooks";
import Login from "./pages/Login";
import * as Member from "./pages/member";
import * as Staff from "./pages/staff";
import * as Fraud from "./pages/fraud";
import * as Admin from "./pages/admin";

type NavItem = [to: string, text: string];
const NAV: Record<string, NavItem[]> = {
  Policyholder: [["/me", "My policy"], ["/me/claims", "My claims"], ["/me/claims/new", "New claim"], ["/me/reminders", "Reminders"], ["/me/notifications", "Notifications"], ["/me/consents", "Consents"]],
  ClaimsOfficer: [["/claims", "Claims queue"], ["/claims/intake", "Cashless intake"], ["/members", "Members"], ["/claims/stats", "Workflow metrics"]],
  FraudAnalyst: [["/fraud", "Fraud queue"], ["/fraud/summary", "Score summary"], ["/fraud/providers", "Provider analytics"], ["/claims", "All claims"]],
  Admin: [["/admin", "Overview"], ["/admin/risk", "Risk dashboard"], ["/admin/outreach", "Outreach review"], ["/claims", "Claims"], ["/fraud", "Fraud"], ["/members", "Members"],
    ["/admin/settings", "Settings"], ["/admin/policy", "Policy rules"], ["/admin/models", "Models"], ["/admin/audit", "Audit log"], ["/admin/users", "Users"]],
};
const HOME: Record<string, string> = { Policyholder: "/me", ClaimsOfficer: "/claims", FraudAnalyst: "/fraud", Admin: "/admin" };
const ORDER = ["Admin", "ClaimsOfficer", "FraudAnalyst", "Policyholder"];
const ROLE_NAME: Record<string, string> = { Admin: "Administrator", ClaimsOfficer: "Claims officer", FraudAnalyst: "Fraud analyst", Policyholder: "Policyholder" };

const primaryRole = (roles: string[]) => ORDER.find(r => roles.includes(r)) ?? "";

function Shell() {
  const user = useUser();
  const nav = useNavigate();
  if (!user) return <Navigate to="/login" replace />;
  const role = primaryRole(user.roles);
  return (
    <div className="flex min-h-full">
      <aside className="sticky top-0 flex h-screen w-56 shrink-0 flex-col border-r border-slate-200 bg-white">
        <div className="flex items-center gap-2 px-4 py-4">
          <img src="/prism.svg" alt="" className="h-6 w-6" />
          <div>
            <div className="text-sm font-semibold leading-tight">PRISM</div>
            <div className="text-[11px] leading-tight text-ink-2">Claims & preventive care</div>
          </div>
        </div>
        <nav className="flex-1 space-y-0.5 overflow-y-auto px-2">
          {NAV[role]?.map(([to, text]) => (
            <NavLink key={to} to={to} end
              className={({ isActive }) => `block rounded-md px-3 py-1.5 text-sm ${isActive ? "bg-brand-50 font-medium text-brand-700" : "text-ink-2 hover:bg-slate-50 hover:text-ink"}`}>
              {text}
            </NavLink>
          ))}
        </nav>
        <div className="border-t border-slate-100 px-4 py-3 text-xs">
          <div className="truncate font-medium text-ink">{user.fullName}</div>
          <div className="truncate text-ink-2">{ROLE_NAME[role]}</div>
          <button className="mt-2 text-brand-600 hover:underline" onClick={async () => { await auth.logout(); nav("/login"); }}>Sign out</button>
        </div>
      </aside>
      <main className="min-w-0 flex-1"><Outlet /></main>
    </div>
  );
}

function Home() {
  const user = useUser();
  return <Navigate to={user ? HOME[primaryRole(user.roles)] ?? "/login" : "/login"} replace />;
}

/** Hide a route from roles that cannot use it (the API enforces the same rule; this only avoids dead pages). */
function Only({ roles, children }: { roles: string[]; children: React.ReactNode }) {
  const user = useUser();
  return user && user.roles.some(r => roles.includes(r)) ? <>{children}</> : <Navigate to="/" replace />;
}

const STAFF = ["ClaimsOfficer", "FraudAnalyst", "Admin"];

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <BrowserRouter>
      <Routes>
        <Route path="/login" element={<Login />} />
        <Route element={<Shell />}>
          <Route index element={<Home />} />
          <Route path="me" element={<Only roles={["Policyholder"]}><Member.Dashboard /></Only>} />
          <Route path="me/claims" element={<Only roles={["Policyholder"]}><Member.Claims /></Only>} />
          <Route path="me/claims/new" element={<Only roles={["Policyholder"]}><Member.NewClaim /></Only>} />
          <Route path="me/claims/:id" element={<Only roles={["Policyholder"]}><Member.ClaimView /></Only>} />
          <Route path="me/reminders" element={<Only roles={["Policyholder"]}><Member.Reminders /></Only>} />
          <Route path="me/notifications" element={<Only roles={["Policyholder"]}><Member.Notifications /></Only>} />
          <Route path="me/consents" element={<Only roles={["Policyholder"]}><Member.Consents /></Only>} />

          <Route path="claims" element={<Only roles={STAFF}><Staff.ClaimsQueue /></Only>} />
          <Route path="claims/intake" element={<Only roles={["ClaimsOfficer", "Admin"]}><Staff.Intake /></Only>} />
          <Route path="claims/stats" element={<Only roles={STAFF}><Staff.Stats /></Only>} />
          <Route path="claims/:id" element={<Only roles={STAFF}><Staff.ClaimView /></Only>} />
          <Route path="members" element={<Only roles={["ClaimsOfficer", "Admin"]}><Staff.Members /></Only>} />
          <Route path="members/:id" element={<Only roles={["ClaimsOfficer", "Admin"]}><Staff.MemberView /></Only>} />

          <Route path="fraud" element={<Only roles={["FraudAnalyst", "Admin"]}><Fraud.Queue /></Only>} />
          <Route path="fraud/summary" element={<Only roles={["FraudAnalyst", "Admin"]}><Fraud.Summary /></Only>} />
          <Route path="fraud/providers" element={<Only roles={["FraudAnalyst", "Admin"]}><Fraud.Providers /></Only>} />

          <Route path="admin" element={<Only roles={["Admin"]}><Admin.Overview /></Only>} />
          <Route path="admin/risk" element={<Only roles={["Admin"]}><Admin.Risk /></Only>} />
          <Route path="admin/outreach" element={<Only roles={["Admin"]}><Admin.Outreach /></Only>} />
          <Route path="admin/settings" element={<Only roles={["Admin"]}><Admin.Settings /></Only>} />
          <Route path="admin/policy" element={<Only roles={["Admin"]}><Admin.Policy /></Only>} />
          <Route path="admin/models" element={<Only roles={["Admin"]}><Admin.Models /></Only>} />
          <Route path="admin/audit" element={<Only roles={["Admin"]}><Admin.Audit /></Only>} />
          <Route path="admin/users" element={<Only roles={["Admin"]}><Admin.Users /></Only>} />
          <Route path="*" element={<Home />} />
        </Route>
      </Routes>
    </BrowserRouter>
  </StrictMode>,
);
