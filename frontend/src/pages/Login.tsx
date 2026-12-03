import { useState } from "react";
import { Navigate, useNavigate } from "react-router-dom";
import { auth } from "../api";
import { useUser } from "../hooks";
import { Button, ErrorBox, Field, inputCls } from "../components/ui";

const DEMO = [
  ["Policyholder", "member1@prism.local"],
  ["Claims officer", "officer@prism.local"],
  ["Fraud analyst", "analyst@prism.local"],
  ["Administrator", "admin@prism.local"],
];

export default function Login() {
  const user = useUser();
  const nav = useNavigate();
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  if (user) return <Navigate to="/" replace />;

  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true); setError(null);
    try { await auth.login(email, password); nav("/"); } catch (err: any) { setError(err.message); } finally { setBusy(false); }
  };

  return (
    <div className="flex min-h-full items-center justify-center p-6">
      <div className="w-full max-w-sm">
        <div className="mb-6 flex items-center gap-3">
          <img src="/prism.svg" alt="" className="h-9 w-9" />
          <div>
            <h1 className="text-lg font-semibold">PRISM</h1>
            <p className="text-xs text-ink-2">Predictive Risk Intelligence for Smart claims Management</p>
          </div>
        </div>
        <form onSubmit={submit} className="space-y-3 rounded-lg border border-slate-200 bg-white p-5">
          <Field label="Email"><input className={inputCls} type="email" autoComplete="username" value={email} onChange={e => setEmail(e.target.value)} required /></Field>
          <Field label="Password"><input className={inputCls} type="password" autoComplete="current-password" value={password} onChange={e => setPassword(e.target.value)} required /></Field>
          <ErrorBox error={error} />
          <Button type="submit" disabled={busy}>{busy ? "Signing in…" : "Sign in"}</Button>
        </form>
        <div className="mt-4 rounded-lg border border-dashed border-slate-300 p-4 text-xs text-ink-2">
          <div className="mb-2 font-medium text-ink">Demo accounts (synthetic data, password <code>Prism@2026</code>)</div>
          <div className="grid grid-cols-[max-content_1fr] gap-x-3 gap-y-1">
            {DEMO.map(([r, e]) => (
              <div key={e} className="contents">
                <span>{r}</span>
                <button type="button" className="text-left text-brand-600 hover:underline" onClick={() => { setEmail(e); setPassword("Prism@2026"); }}>{e}</button>
              </div>
            ))}
          </div>
        </div>
      </div>
    </div>
  );
}
