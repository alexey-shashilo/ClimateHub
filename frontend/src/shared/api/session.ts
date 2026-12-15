import { apiBaseUrl, ApiError, readApiError } from './http';

const storageKey = 'climate-hub.refresh-token';
type SessionState = 'restoring' | 'restore-error' | 'signed-out' | 'expired' | 'authenticated';
interface Tokens {
  accessToken: string;
  refreshToken: string;
  expiresAt: string;
}

export function createSession(baseUrl: string) {
  let state: SessionState = 'restoring';
  let tokens: Tokens | undefined;
  let refreshInFlight: Promise<Tokens> | undefined;
  let lifetime = new AbortController();
  const listeners = new Set<() => void>();

  function setState(next: SessionState) {
    state = next;
    listeners.forEach((listener) => listener());
  }

  function readStoredRefresh() {
    try { return sessionStorage.getItem(storageKey); } catch { return null; }
  }

  function storeRefresh(refreshToken?: string) {
    try {
      if (refreshToken) sessionStorage.setItem(storageKey, refreshToken);
      else sessionStorage.removeItem(storageKey);
    } catch { /* The in-memory session still works if browser storage is disabled. */ }
  }

  function clear(next: 'signed-out' | 'expired') {
    lifetime.abort();
    lifetime = new AbortController();
    tokens = undefined;
    refreshInFlight = undefined;
    storeRefresh();
    setState(next);
  }

  async function post(action: string, body: unknown, accessToken?: string, signal?: AbortSignal) {
    const response = await fetch(`${baseUrl}/api/v1/auth/${action}`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        ...(accessToken ? { Authorization: `Bearer ${accessToken}` } : {}),
      },
      body: JSON.stringify(body),
      signal,
      cache: 'no-store',
    });
    if (!response.ok) throw await readApiError(response);
    return response;
  }

  async function accept(response: Response): Promise<Tokens> {
    const result = await response.json() as Partial<Tokens> | null;
    if (!result?.accessToken || typeof result.accessToken !== 'string' ||
      !result.refreshToken || typeof result.refreshToken !== 'string' ||
      typeof result.expiresAt !== 'string' || !Number.isFinite(Date.parse(result.expiresAt))) {
      throw new Error('Invalid authentication response');
    }
    return { accessToken: result.accessToken, refreshToken: result.refreshToken, expiresAt: result.expiresAt };
  }

  function save(next: Tokens) {
    tokens = next;
    storeRefresh(next.refreshToken);
    if (state !== 'authenticated') setState('authenticated');
    return next;
  }

  function revoke(pair: Tokens) {
    return post('revoke', { refreshToken: pair.refreshToken }, pair.accessToken);
  }

  function refresh(refreshToken: string): Promise<Tokens> {
    if (refreshInFlight) return refreshInFlight;
    const signal = lifetime.signal;
    // Rotation invalidates the old token; all callers must share this request.
    refreshInFlight = post('refresh', { refreshToken }).then(accept).then(async (next) => {
      if (signal.aborted) {
        await revoke(next).catch(() => {});
        signal.throwIfAborted();
      }
      return save(next);
    }).catch((error: unknown) => {
      if (!signal.aborted && error instanceof ApiError && error.status === 401) clear('expired');
      throw error;
    }).finally(() => {
      if (!signal.aborted) refreshInFlight = undefined;
    });
    return refreshInFlight;
  }

  return {
    getSnapshot: () => state,
    subscribe(listener: () => void) {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    async restore() {
      if (state !== 'restoring' && state !== 'restore-error') return;
      const saved = readStoredRefresh();
      if (!saved) {
        setState('signed-out');
        return;
      }
      const signal = lifetime.signal;
      if (state !== 'restoring') setState('restoring');
      try {
        await refresh(saved);
      } catch {
        if (!signal.aborted) setState('restore-error');
      }
    },
    async signIn(email: string, password: string) {
      const signal = lifetime.signal;
      const next = await accept(await post('login', { email, password }, undefined, signal));
      signal.throwIfAborted();
      save(next);
    },
    async signOut() {
      const current = tokens;
      const pending = refreshInFlight;
      clear('signed-out');
      try {
        if (pending) {
          // A successful in-flight refresh revokes its rotated token instead of saving it.
          try {
            await pending;
          } catch (error) {
            // AbortError after rotation means refresh already attempted to revoke the new pair.
            if (current && !(error instanceof DOMException && error.name === 'AbortError')) {
              await revoke(current);
            }
          }
        } else if (current) {
          if (Date.parse(current.expiresAt) <= Date.now()) {
            await revoke(await accept(await post('refresh', { refreshToken: current.refreshToken })));
          } else {
            await revoke(current);
          }
        }
      } catch { /* Local sign-out must succeed even if revocation cannot reach the server. */ }
    },
    async fetch(input: string, init: RequestInit = {}) {
      if (!tokens) throw new ApiError('Sign in to continue.', 401);
      const signal = init.signal ? AbortSignal.any([lifetime.signal, init.signal]) : lifetime.signal;
      const send = (pair: Tokens) => {
        signal.throwIfAborted();
        const headers = new Headers(init.headers);
        headers.set('Authorization', `Bearer ${pair.accessToken}`);
        return fetch(input, { ...init, headers, signal, cache: 'no-store' });
      };

      signal.throwIfAborted();
      const used = refreshInFlight ? await refreshInFlight :
        Date.parse(tokens.expiresAt) > Date.now() ? tokens : await refresh(tokens.refreshToken);
      const response = await send(used);
      signal.throwIfAborted();
      if (response.status !== 401) return response;

      void response.body?.cancel().catch(() => {});
      const next = tokens !== used ? tokens : await refresh(used.refreshToken);
      if (!next) throw new ApiError('Sign in to continue.', 401);
      const retried = await send(next);
      signal.throwIfAborted();
      if (retried.status === 401 && tokens === next) clear('expired');
      return retried;
    },
  };
}

export const browserSession = createSession(apiBaseUrl);
