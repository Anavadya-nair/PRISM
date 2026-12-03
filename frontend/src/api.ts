// Thin fetch wrapper: attaches the access token, refreshes it once on 401, and surfaces API errors as Error(message).

export interface User { id: string; email: string; fullName: string; memberId?: string | null; roles: string[] }
interface Session { accessToken: string; refreshToken: string; user: User }

const KEY = "prism.session";
let session: Session | null = JSON.parse(localStorage.getItem(KEY) ?? "null");
const listeners = new Set<(u: User | null) => void>();

function save(s: Session | null) {
  session = s;
  if (s) localStorage.setItem(KEY, JSON.stringify(s)); else localStorage.removeItem(KEY);
  listeners.forEach(l => l(s?.user ?? null));
}

export const auth = {
  user: () => session?.user ?? null,
  subscribe(fn: (u: User | null) => void) { listeners.add(fn); return () => { listeners.delete(fn); }; },
  async login(email: string, password: string) {
    const r = await fetch("/api/auth/login", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ email, password }) });
    if (!r.ok) throw new Error((await safeJson(r))?.error ?? (r.status === 429 ? "too many attempts, wait a minute" : "login failed"));
    save(await r.json());
  },
  async logout() {
    const s = session;
    save(null);
    if (s) await fetch("/api/auth/logout", { method: "POST", headers: { "Content-Type": "application/json", Authorization: `Bearer ${s.accessToken}` }, body: JSON.stringify({ refreshToken: s.refreshToken }) }).catch(() => {});
  },
};

let refreshing: Promise<boolean> | null = null;
async function refresh(): Promise<boolean> {
  if (!session) return false;
  refreshing ??= (async () => {
    const r = await fetch("/api/auth/refresh", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ refreshToken: session!.refreshToken }) });
    if (!r.ok) { save(null); return false; }
    save(await r.json());
    return true;
  })().finally(() => { refreshing = null; });
  return refreshing;
}

async function safeJson(r: Response) { try { return await r.json(); } catch { return null; } }

export async function api<T = any>(path: string, init: RequestInit = {}, retried = false): Promise<T> {
  const headers = new Headers(init.headers);
  if (session) headers.set("Authorization", `Bearer ${session.accessToken}`);
  if (init.body && !(init.body instanceof FormData)) headers.set("Content-Type", "application/json");
  const r = await fetch(`/api${path}`, { ...init, headers });
  if (r.status === 401 && !retried && session && await refresh()) return api<T>(path, init, true);
  if (!r.ok) {
    const body = await safeJson(r);
    const details = body?.details?.map((d: any) => `${d.propertyName}: ${d.errorMessage}`).join("; ");
    throw new Error(body?.error ? (details ? `${body.error} — ${details}` : body.error) : `${r.status} ${r.statusText}`);
  }
  if (r.status === 204) return undefined as T;
  return (await safeJson(r)) as T;
}

export const post = <T = any>(path: string, body?: unknown) => api<T>(path, { method: "POST", body: body === undefined ? undefined : JSON.stringify(body) });
export const put = <T = any>(path: string, body?: unknown) => api<T>(path, { method: "PUT", body: JSON.stringify(body) });
