import { act, renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { apiBaseUrl } from '@shared/api/http';
import { browserSession } from '@shared/api/session';
import { queryKeys } from '@shared/lib/query-keys';
import { streamEnvironmentEvents } from '@shared/lib/sse-realtime';
import { useRealtimeEnvironment } from '@shared/lib/use-realtime-environment';
import { useRoomEnvironment } from '@features/building-navigation/hooks';
import { roomApi } from '@shared/api/endpoints';

vi.mock('@shared/api/http', async (importOriginal) => ({
  ...await importOriginal<typeof import('@shared/api/http')>(),
  mocksEnabled: false,
}));

function stream() {
  const encoder = new TextEncoder();
  let controller: ReadableStreamDefaultController<Uint8Array>;
  const cancel = vi.fn();
  const response = new Response(new ReadableStream<Uint8Array>({
    start(value) { controller = value; },
    cancel,
  }), { headers: { 'Content-Type': 'text/event-stream; charset=utf-8' } });
  return {
    response,
    push: (text: string) => controller.enqueue(encoder.encode(text)),
    close: () => controller.close(),
    cancel,
  };
}

const event = (roomId: string, type = 'environment.updated', name = 'environment') =>
  `event: ${name}\ndata: ${JSON.stringify({ type, roomId })}\n\n`;

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

it('opens an authenticated stream without URL credentials and resumes with Last-Event-ID', async () => {
  vi.useFakeTimers();
  const first = stream();
  const second = stream();
  const fetcher = vi.fn<typeof browserSession.fetch>()
    .mockResolvedValueOnce(Response.json({
      accessToken: 'test-access', refreshToken: 'test-refresh', expiresAt: new Date(Date.now() + 60_000).toISOString(),
    }))
    .mockResolvedValueOnce(first.response)
    .mockResolvedValueOnce(second.response)
    .mockResolvedValueOnce(new Response(null, { status: 204 }));
  vi.stubGlobal('fetch', fetcher);
  await browserSession.signIn('person@example.com', 'password');
  const controller = new AbortController();
  const onEvent = vi.fn();
  const done = streamEnvironmentEvents(controller.signal, onEvent);
  first.push(': connected\r\n\r\nid: 9\r\nevent: environment\r');
  first.push('\ndata: {"roomId":"a",\r\ndata: "type":"environment.updated"}\r\n\r\n');
  first.close();
  await vi.advanceTimersByTimeAsync(2_000);
  expect(onEvent).toHaveBeenCalledExactlyOnceWith({ type: 'environment.updated', roomId: 'a' });
  for (const [url, init] of fetcher.mock.calls.slice(1)) {
    expect(url).toBe(`${apiBaseUrl}/api/v1/events/all`);
    const headers = new Headers(init?.headers);
    expect(headers.get('Authorization')).toBe('Bearer test-access');
    expect(headers.get('Accept')).toBe('text/event-stream');
  }
  expect(new Headers(fetcher.mock.calls[2][1]?.headers).get('Last-Event-ID')).toBe('9');
  controller.abort();
  await done;
  expect(second.cancel).toHaveBeenCalledOnce();
  await browserSession.signOut();
});

it.each(['0', '9007199254740993'])('resumes from checkpoint %s without emitting an event', async (id) => {
  vi.useFakeTimers();
  const first = stream();
  const second = stream();
  const fetcher = vi.spyOn(browserSession, 'fetch')
    .mockResolvedValueOnce(first.response)
    .mockResolvedValueOnce(second.response);
  const controller = new AbortController();
  const onEvent = vi.fn();
  const done = streamEnvironmentEvents(controller.signal, onEvent);
  first.push(`: connected\nid: ${id}\n\n`);
  first.close();
  await vi.advanceTimersByTimeAsync(2_000);

  expect(onEvent).not.toHaveBeenCalled();
  expect(new Headers(fetcher.mock.calls[1][1]?.headers).get('Last-Event-ID')).toBe(id);
  second.push(event('a'));
  await vi.advanceTimersByTimeAsync(0);
  expect(onEvent).toHaveBeenCalledExactlyOnceWith({ type: 'environment.updated', roomId: 'a' });
  controller.abort();
  await done;
});

it('refreshes the snapshot on reconnect without a checkpoint', async () => {
  vi.useFakeTimers();
  const first = stream();
  const second = stream();
  vi.spyOn(browserSession, 'fetch').mockResolvedValueOnce(first.response).mockResolvedValueOnce(second.response);
  const controller = new AbortController();
  const connection = vi.fn();
  const done = streamEnvironmentEvents(controller.signal, vi.fn(), connection);
  first.close();
  await vi.advanceTimersByTimeAsync(2_000);
  expect(connection.mock.calls).toEqual([[true, false], [false], [true, true]]);
  controller.abort();
  await done;
});

it('polls the room snapshot when the user has no SSE permission', async () => {
  vi.useFakeTimers();
  vi.spyOn(browserSession, 'fetch').mockResolvedValue(new Response(null, { status: 403 }));
  const snapshot = vi.spyOn(roomApi, 'getEnvironment').mockResolvedValue({} as Awaited<ReturnType<typeof roomApi.getEnvironment>>);
  const queryClient = new QueryClient();
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
  const { result, unmount } = renderHook(() => {
    const live = useRealtimeEnvironment('a');
    useRoomEnvironment('a', live);
    return live;
  }, { wrapper });
  await act(async () => { await vi.advanceTimersByTimeAsync(0); });
  expect(result.current).toBe(false);
  expect(snapshot).toHaveBeenCalledTimes(1);
  await act(async () => { await vi.advanceTimersByTimeAsync(15_000); });
  expect(snapshot).toHaveBeenCalledTimes(2);
  unmount();
  queryClient.clear();
});

it('invalidates only the current room and replaces its stream on room changes and unmount', async () => {
  const streams: ReturnType<typeof stream>[] = [];
  const connection = vi.spyOn(browserSession, 'fetch').mockImplementation(async () => {
    const source = stream();
    streams.push(source);
    return source.response;
  });
  const queryClient = new QueryClient();
  const invalidate = vi.spyOn(queryClient, 'invalidateQueries');
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
  const { rerender, unmount } = renderHook(({ roomId }) => useRealtimeEnvironment(roomId), {
    initialProps: { roomId: 'a' }, wrapper, reactStrictMode: true,
  });
  expect(connection).toHaveBeenCalledTimes(2);
  expect(connection.mock.calls[0][1]?.signal?.aborted).toBe(true);
  await act(async () => {
    streams[1].push(event('b') + event('a', 'command.sent', 'command') +
      'event: environment\ndata: not JSON\n\n' + event('a', 'environment.unrelated') + event('a'));
  });
  expect(invalidate.mock.calls.map(([filter]) => filter?.queryKey)).toEqual([queryKeys.rooms.environment('a')]);

  rerender({ roomId: 'b' });
  expect(connection.mock.calls[1][1]?.signal?.aborted).toBe(true);
  expect(streams[1].cancel).toHaveBeenCalledOnce();
  await act(async () => {
    streams[2].push(event('a') + event('b', 'environment.state.changed'));
  });
  expect(invalidate.mock.calls.map(([filter]) => filter?.queryKey)).toEqual([
    queryKeys.rooms.environment('a'), queryKeys.rooms.environment('b'),
  ]);
  unmount();
  expect(connection.mock.calls[2][1]?.signal?.aborted).toBe(true);
  expect(streams[2].cancel).toHaveBeenCalledOnce();
});
