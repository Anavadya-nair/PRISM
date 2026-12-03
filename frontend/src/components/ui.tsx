import type { ReactNode } from "react";
import { Link } from "react-router-dom";

export const inr = (v: number | null | undefined) =>
  v == null ? "—" : "₹" + Number(v).toLocaleString("en-IN", { maximumFractionDigits: 2, minimumFractionDigits: 0 });
export const pct = (v: number | null | undefined, d = 1) => (v == null ? "—" : `${(v * 100).toFixed(d)}%`);
export const date = (v: string | null | undefined) => (v ? new Date(v.length === 10 ? v + "T00:00:00" : v).toLocaleDateString("en-IN", { day: "2-digit", month: "short", year: "numeric" }) : "—");
export const dateTime = (v: string | null | undefined) => (v ? new Date(v).toLocaleString("en-IN", { day: "2-digit", month: "short", year: "numeric", hour: "2-digit", minute: "2-digit" }) : "—");
const ACRONYMS = new Set(["icu", "ot", "id", "iol", "ped", "si", "tpa", "obg"]);
export const label = (s: string | null | undefined) =>
  (s ?? "").replace(/_/g, " ").replace(/([a-z])([A-Z])/g, "$1 $2").toLowerCase()
    .split(" ").map(w => (ACRONYMS.has(w) ? w.toUpperCase() : w)).join(" ").replace(/^\w/, c => c.toUpperCase());

export function Page({ title, subtitle, actions, children }: { title: string; subtitle?: ReactNode; actions?: ReactNode; children: ReactNode }) {
  return (
    <div className="mx-auto max-w-7xl px-6 py-6">
      <div className="mb-5 flex flex-wrap items-end justify-between gap-3">
        <div>
          <h1 className="text-xl font-semibold text-ink">{title}</h1>
          {subtitle && <p className="mt-0.5 text-sm text-ink-2">{subtitle}</p>}
        </div>
        {actions && <div className="flex gap-2">{actions}</div>}
      </div>
      <div className="space-y-5">{children}</div>
    </div>
  );
}

export function Card({ title, actions, children, className = "", pad = true }: { title?: ReactNode; actions?: ReactNode; children: ReactNode; className?: string; pad?: boolean }) {
  return (
    <section className={`rounded-lg border border-slate-200 bg-white ${className}`}>
      {title && (
        <header className="flex items-center justify-between gap-2 border-b border-slate-100 px-4 py-2.5">
          <h2 className="text-sm font-semibold text-ink">{title}</h2>
          {actions}
        </header>
      )}
      <div className={pad ? "p-4" : ""}>{children}</div>
    </section>
  );
}

export function Stat({ label, value, hint }: { label: string; value: ReactNode; hint?: ReactNode }) {
  return (
    <div className="rounded-lg border border-slate-200 bg-white px-4 py-3">
      <div className="text-xs font-medium uppercase tracking-wide text-ink-2">{label}</div>
      <div className="tabular mt-1 text-2xl font-semibold text-ink">{value}</div>
      {hint && <div className="mt-0.5 text-xs text-ink-2">{hint}</div>}
    </div>
  );
}

export const Grid = ({ cols = 4, children }: { cols?: 2 | 3 | 4; children: ReactNode }) => (
  <div className={`grid gap-4 sm:grid-cols-2 ${cols === 4 ? "lg:grid-cols-4" : cols === 3 ? "lg:grid-cols-3" : ""}`}>{children}</div>
);

type Tone = "neutral" | "good" | "warn" | "bad" | "info";
const tones: Record<Tone, string> = {
  neutral: "bg-slate-100 text-slate-700 ring-slate-200",
  good: "bg-green-50 text-green-800 ring-green-200",
  warn: "bg-amber-50 text-amber-800 ring-amber-200",
  bad: "bg-red-50 text-red-800 ring-red-200",
  info: "bg-brand-50 text-brand-700 ring-brand-100",
};
const icons: Record<Tone, string> = { neutral: "", good: "✓ ", warn: "! ", bad: "✕ ", info: "" };

export function Badge({ tone = "neutral", children }: { tone?: Tone; children: ReactNode }) {
  return <span className={`inline-flex items-center whitespace-nowrap rounded px-1.5 py-0.5 text-xs font-medium ring-1 ring-inset ${tones[tone]}`}>{icons[tone]}{children}</span>;
}

const stateTone: Record<string, Tone> = {
  Approved: "good", PartiallyApproved: "good", Denied: "bad", Ineligible: "bad", ClosedIncomplete: "neutral",
  FraudReview: "warn", SeniorReview: "warn", AwaitingDocuments: "info", Received: "info", Adjudicated: "info",
};
export const StateBadge = ({ state }: { state: string }) => <Badge tone={stateTone[state] ?? "neutral"}>{label(state)}</Badge>;
export const BandBadge = ({ band }: { band?: string | null }) =>
  band ? <Badge tone={band === "High" ? "bad" : band === "Medium" ? "warn" : "good"}>{band}</Badge> : <span className="text-ink-2">—</span>;

export function Button({ children, onClick, kind = "primary", type = "button", disabled, small }: {
  children: ReactNode; onClick?: () => void; kind?: "primary" | "secondary" | "danger"; type?: "button" | "submit"; disabled?: boolean; small?: boolean;
}) {
  const k = {
    primary: "bg-brand-500 text-white hover:bg-brand-600 disabled:bg-slate-300",
    secondary: "bg-white text-ink ring-1 ring-inset ring-slate-300 hover:bg-slate-50 disabled:text-slate-400",
    danger: "bg-red-600 text-white hover:bg-red-700 disabled:bg-slate-300",
  }[kind];
  return (
    <button type={type} onClick={onClick} disabled={disabled}
      className={`${k} ${small ? "px-2.5 py-1 text-xs" : "px-3.5 py-2 text-sm"} rounded-md font-medium transition-colors disabled:cursor-not-allowed`}>
      {children}
    </button>
  );
}

export const Loading = () => <div className="py-10 text-center text-sm text-ink-2">Loading…</div>;
export const ErrorBox = ({ error }: { error: string | null | undefined }) =>
  error ? <div role="alert" className="rounded-md border border-red-200 bg-red-50 px-3 py-2 text-sm text-red-800">✕ {error}</div> : null;
export const Empty = ({ children }: { children: ReactNode }) => <div className="py-8 text-center text-sm text-ink-2">{children}</div>;

export function Table<T>({ rows, columns, rowKey, empty = "Nothing here yet." }: {
  rows: T[]; rowKey: (r: T) => string | number; empty?: string;
  columns: { header: string; cell: (r: T) => ReactNode; align?: "right"; className?: string }[];
}) {
  if (!rows.length) return <Empty>{empty}</Empty>;
  return (
    <div className="overflow-x-auto">
      <table className="w-full text-sm">
        <thead>
          <tr className="border-b border-slate-200 text-left text-xs uppercase tracking-wide text-ink-2">
            {columns.map(c => <th key={c.header} className={`px-3 py-2 font-medium ${c.align === "right" ? "text-right" : ""}`}>{c.header}</th>)}
          </tr>
        </thead>
        <tbody>
          {rows.map(r => (
            <tr key={rowKey(r)} className="border-b border-slate-100 last:border-0 hover:bg-slate-50">
              {columns.map(c => <td key={c.header} className={`px-3 py-2 align-top ${c.align === "right" ? "tabular text-right" : ""} ${c.className ?? ""}`}>{c.cell(r)}</td>)}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

export function Pager({ page, pageSize, total, onPage }: { page: number; pageSize: number; total: number; onPage: (p: number) => void }) {
  const pages = Math.max(1, Math.ceil(total / pageSize));
  return (
    <div className="flex items-center justify-between border-t border-slate-100 px-3 py-2 text-xs text-ink-2">
      <span className="tabular">{total.toLocaleString("en-IN")} total · page {page} of {pages}</span>
      <div className="flex gap-2">
        <Button small kind="secondary" disabled={page <= 1} onClick={() => onPage(page - 1)}>Previous</Button>
        <Button small kind="secondary" disabled={page >= pages} onClick={() => onPage(page + 1)}>Next</Button>
      </div>
    </div>
  );
}

export const A = ({ to, children }: { to: string; children: ReactNode }) => <Link to={to} className="font-medium text-brand-600 hover:underline">{children}</Link>;

export function Field({ label, children, hint }: { label: string; children: ReactNode; hint?: ReactNode }) {
  return (
    <label className="block">
      <span className="mb-1 block text-xs font-medium text-ink-2">{label}</span>
      {children}
      {hint && <span className="mt-1 block text-xs text-ink-2">{hint}</span>}
    </label>
  );
}
export const inputBase = "rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm focus:border-brand-500 focus:outline-none focus:ring-2 focus:ring-brand-100";
export const inputCls = `${inputBase} w-full`;

export function KV({ items }: { items: [string, ReactNode][] }) {
  return (
    <dl className="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-4 gap-y-1.5 text-sm">
      {items.map(([k, v]) => (
        <div key={k} className="contents">
          <dt className="text-ink-2">{k}</dt>
          <dd className="break-words text-ink">{v}</dd>
        </div>
      ))}
    </dl>
  );
}
