import { useCallback, useEffect, useState, useSyncExternalStore } from "react";
import { api, auth, type User } from "./api";

export function useUser(): User | null {
  return useSyncExternalStore(auth.subscribe, auth.user);
}

/** Load a resource; `reload()` re-fetches. */
export function useApi<T = any>(path: string | null) {
  const [data, setData] = useState<T | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(!!path);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    if (!path) return;
    let live = true;
    setLoading(true);
    api<T>(path).then(d => { if (live) { setData(d); setError(null); } })
      .catch(e => { if (live) setError(e.message); })
      .finally(() => { if (live) setLoading(false); });
    return () => { live = false; };
  }, [path, tick]);
  const reload = useCallback(() => setTick(t => t + 1), []);
  return { data, error, loading, reload, setData };
}
