import { renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { getApiClient } from '@shared/api/client';
import { useRealtimeEnvironment } from '@shared/lib/use-realtime-environment';

vi.mock('@shared/api/http', async (importOriginal) => ({
  ...await importOriginal<typeof import('@shared/api/http')>(),
  apiBaseUrl: '',
  mocksEnabled: true,
}));

afterEach(() => vi.unstubAllGlobals());

it('uses the mock transport without login and does not open a live room stream', async () => {
  const fetcher = vi.fn<(url: string, init?: RequestInit) => Promise<Response>>().mockResolvedValue(Response.json([]));
  vi.stubGlobal('fetch', fetcher);
  const queryClient = new QueryClient();
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
  renderHook(() => useRealtimeEnvironment('room-1'), { wrapper });
  expect(await getApiClient().get('/api/v1/buildings')).toEqual([]);
  expect(fetcher).toHaveBeenCalledOnce();
  expect(fetcher.mock.calls[0][0]).toBe('/api/v1/buildings');
  expect(new Headers(fetcher.mock.calls[0][1]?.headers).has('Authorization')).toBe(false);
});
