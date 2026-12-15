import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createSession } from '@shared/api/session';
import { createApiClient } from '@shared/api/client';

const pair = (suffix: string) => ({
  accessToken: `access-${suffix}`,
  refreshToken: `refresh-${suffix}`,
  expiresAt: new Date(Date.now() + 60_000).toISOString(),
});

const request = vi.fn<(url: string, init?: RequestInit) => Promise<Response>>();
const storageKey = 'climate-hub.refresh-token';
const json = (body: unknown, status = 200) => Response.json(body, { status });
const authorization = (init?: RequestInit) => new Headers(init?.headers).get('Authorization');

beforeEach(() => {
  sessionStorage.clear();
  request.mockReset();
  vi.stubGlobal('fetch', request);
});

afterEach(() => vi.unstubAllGlobals());

describe('browser session', () => {
  it('signs in, sends a bearer on API requests, and restores via refresh after a reload', async () => {
    const first = createSession('');
    request.mockResolvedValueOnce(json(pair('one')))
      .mockResolvedValueOnce(json([]))
      .mockResolvedValueOnce(json(pair('two')));
    await first.restore();
    expect(first.getSnapshot()).toBe('signed-out');
    await first.signIn('person@example.com', 'password');
    expect(request.mock.calls[0][0]).toBe('/api/v1/auth/login');
    expect(JSON.parse(String(request.mock.calls[0][1]?.body))).toEqual({ email: 'person@example.com', password: 'password' });
    expect(authorization(request.mock.calls[0][1])).toBeNull();
    expect(sessionStorage.getItem(storageKey)).toBe('refresh-one');
    expect(await createApiClient('', first.fetch).get('/api/v1/buildings')).toEqual([]);
    expect(authorization(request.mock.calls[1][1])).toBe('Bearer access-one');

    const reloaded = createSession('');
    await Promise.all([reloaded.restore(), reloaded.restore()]);
    expect(reloaded.getSnapshot()).toBe('authenticated');
    expect(request).toHaveBeenCalledTimes(3);
    expect(request.mock.calls[2][0]).toBe('/api/v1/auth/refresh');
    expect(JSON.parse(String(request.mock.calls[2][1]?.body))).toEqual({ refreshToken: 'refresh-one' });
    expect(sessionStorage.getItem(storageKey)).toBe('refresh-two');
  });

  it('deduplicates concurrent 401 refreshes, retries once, and leaves 403 as an ordinary error', async () => {
    const session = createSession('');
    request.mockResolvedValueOnce(json(pair('old'))).mockImplementation(async (url, init) => {
      if (url.endsWith('/refresh')) return json(pair('new'));
      if (authorization(init) === 'Bearer access-old') return json({}, 401);
      return url.endsWith('/denied') ? json({}, 403) : json([]);
    });
    await session.signIn('person@example.com', 'password');
    const api = createApiClient('', session.fetch);
    const results = await Promise.allSettled([api.get('/buildings'), api.get('/denied')]);
    expect(results[0]).toEqual({ status: 'fulfilled', value: [] });
    expect(results[1]).toMatchObject({ status: 'rejected', reason: { status: 403 } });
    expect(request.mock.calls.filter(([url]) => url.endsWith('/refresh'))).toHaveLength(1);
    expect(request.mock.calls.filter(([url]) => url.endsWith('/buildings'))).toHaveLength(2);
    expect(session.getSnapshot()).toBe('authenticated');
  });

  it('keeps the refresh token on a transient restore error but removes it after rejection', async () => {
    sessionStorage.setItem(storageKey, 'refresh-invalid');
    request.mockRejectedValueOnce(new TypeError('offline')).mockResolvedValueOnce(json({}, 401));
    const session = createSession('');
    await session.restore();
    expect(session.getSnapshot()).toBe('restore-error');
    expect(sessionStorage.getItem(storageKey)).toBe('refresh-invalid');
    await session.restore();
    expect(session.getSnapshot()).toBe('expired');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
    await expect(session.fetch('/api/v1/buildings')).rejects.toMatchObject({ status: 401 });
  });

  it('expires the session if replay is unauthorized rather than refreshing indefinitely', async () => {
    const session = createSession('');
    request.mockResolvedValueOnce(json(pair('old'))).mockResolvedValueOnce(json({}, 401))
      .mockResolvedValueOnce(json(pair('new'))).mockResolvedValueOnce(json({}, 401));
    await session.signIn('person@example.com', 'password');
    await expect(createApiClient('', session.fetch).get('/buildings')).rejects.toMatchObject({ status: 401 });
    expect(session.getSnapshot()).toBe('expired');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
    expect(request).toHaveBeenCalledTimes(4);
  });

  it('aborts protected requests and revokes the rotated token when sign-out races refresh', async () => {
    const session = createSession('');
    let finishRefresh: (response: Response) => void = () => {};
    request.mockResolvedValueOnce(json({ ...pair('old'), expiresAt: new Date(0).toISOString() }))
      .mockImplementationOnce(() => new Promise((resolve) => { finishRefresh = resolve; }))
      .mockResolvedValueOnce(new Response(null, { status: 204 }));
    await session.signIn('person@example.com', 'password');
    const interrupted = session.fetch('/buildings');
    const signedOut = session.signOut();
    finishRefresh(json(pair('new')));
    await expect(interrupted).rejects.toMatchObject({ name: 'AbortError' });
    await signedOut;
    expect(session.getSnapshot()).toBe('signed-out');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
    const [url, init] = request.mock.calls[2];
    expect(url).toBe('/api/v1/auth/revoke');
    expect(authorization(init)).toBe('Bearer access-new');
    expect(JSON.parse(String(init?.body))).toEqual({ refreshToken: 'refresh-new' });
  });

  it('attempts to revoke the existing token when refresh is throttled during sign-out', async () => {
    const session = createSession('');
    let finishRefresh!: (response: Response) => void;
    request.mockResolvedValueOnce(json(pair('old')))
      .mockResolvedValueOnce(json({}, 401))
      .mockImplementationOnce(() => new Promise((resolve) => { finishRefresh = resolve; }))
      .mockResolvedValueOnce(new Response(null, { status: 204 }));
    await session.signIn('person@example.com', 'password');
    const interrupted = session.fetch('/buildings');
    await vi.waitFor(() => expect(request).toHaveBeenCalledTimes(3));
    const signedOut = session.signOut();
    expect(session.getSnapshot()).toBe('signed-out');
    finishRefresh(json({}, 429));
    await expect(interrupted).rejects.toMatchObject({ status: 429 });
    await signedOut;
    const [url, init] = request.mock.calls[3];
    expect(url).toBe('/api/v1/auth/revoke');
    expect(authorization(init)).toBe('Bearer access-old');
    expect(JSON.parse(String(init?.body))).toEqual({ refreshToken: 'refresh-old' });
  });
});
