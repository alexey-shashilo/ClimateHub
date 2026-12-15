import { apiBaseUrl, ApiError } from '@shared/api/http';
import { browserSession } from '@shared/api/session';

interface Frame {
  event: string;
  data: string;
  id?: string;
}

interface EnvironmentEvent {
  type: 'environment.updated' | 'environment.state.changed';
  roomId: string;
}

async function readFrames(body: ReadableStream<Uint8Array>, signal: AbortSignal, onFrame: (frame: Frame) => void) {
  const reader = body.getReader();
  const cancel = () => { void reader.cancel().catch(() => {}); };
  signal.addEventListener('abort', cancel, { once: true });
  if (signal.aborted) cancel();
  const decoder = new TextDecoder();
  let buffer = '';
  let event = '';
  let data: string[] = [];
  let id: string | undefined;

  function readLine(line: string) {
    if (line === '') {
      if (data.length || id !== undefined) onFrame({ event, data: data.join('\n'), id });
      event = '';
      data = [];
      id = undefined;
      return;
    }
    const colon = line.indexOf(':');
    const field = colon < 0 ? line : line.slice(0, colon);
    const value = colon < 0 ? '' : line.slice(colon + 1).replace(/^ /, '');
    if (field === 'event') event = value;
    if (field === 'data') data.push(value);
    if (field === 'id' && !value.includes('\0')) id = value;
  }

  try {
    while (!signal.aborted) {
      const { value, done } = await reader.read();
      if (signal.aborted) break;
      buffer += decoder.decode(value, { stream: !done });
      // Defer a trailing CR: the LF of a CRLF pair may arrive in the next chunk.
      const endings = /\r\n|\n|\r(?!$)/g;
      let start = 0;
      for (const match of buffer.matchAll(endings)) {
        readLine(buffer.slice(start, match.index));
        start = match.index + match[0].length;
      }
      buffer = buffer.slice(start);
      if (done) {
        if (buffer.endsWith('\r')) readLine(buffer.slice(0, -1));
        break;
      }
    }
  } finally {
    signal.removeEventListener('abort', cancel);
    reader.releaseLock();
  }
}

function parseEnvironmentEvent(frame: Frame): EnvironmentEvent | undefined {
  if (frame.event !== 'environment') return;
  let payload: Partial<EnvironmentEvent> | null;
  try { payload = JSON.parse(frame.data); } catch { return; }
  if (typeof payload?.roomId === 'string' &&
    (payload.type === 'environment.updated' || payload.type === 'environment.state.changed')) {
    return { type: payload.type, roomId: payload.roomId };
  }
}

function waitToReconnect(delay: number, signal: AbortSignal) {
  return new Promise<void>((resolve) => {
    if (signal.aborted) return resolve();
    const finish = () => {
      clearTimeout(timer);
      signal.removeEventListener('abort', finish);
      resolve();
    };
    const timer = setTimeout(finish, delay);
    signal.addEventListener('abort', finish, { once: true });
  });
}

export async function streamEnvironmentEvents(signal: AbortSignal, onEvent: (event: EnvironmentEvent) => void,
  onConnectionChange?: (connected: boolean, refreshSnapshot?: boolean) => void) {
  let lastEventId = '';
  let backoff = 2_000;
  let attempted = false;
  while (!signal.aborted) {
    let delay = backoff;
    const refreshSnapshot = attempted && !lastEventId;
    attempted = true;
    try {
      const response = await browserSession.fetch(`${apiBaseUrl}/api/v1/events/all`, {
        headers: {
          Accept: 'text/event-stream',
          ...(lastEventId ? { 'Last-Event-ID': lastEventId } : {}),
        },
        signal,
      });
      const type = response.headers.get('Content-Type')?.split(';')[0].trim().toLowerCase();
      if (response.status !== 200 || type !== 'text/event-stream' || !response.body) {
        void response.body?.cancel().catch(() => {});
        if (response.status === 429) delay = 60_000;
        else if (response.status !== 408 && response.status < 500) return;
      } else {
        if (signal.aborted) {
          void response.body.cancel().catch(() => {});
          return;
        }
        onConnectionChange?.(true, refreshSnapshot);
        await readFrames(response.body, signal, (frame) => {
          if (frame.id !== undefined && /^(?:0|[1-9]\d*)?$/.test(frame.id)) lastEventId = frame.id;
          if (!frame.data) return; // An ID-only checkpoint is not a delivered event.
          backoff = 2_000;
          const event = parseEnvironmentEvent(frame);
          if (event) onEvent(event);
        });
        delay = backoff;
      }
    } catch (error) {
      if (error instanceof ApiError && error.status < 500) {
        if (error.status === 429) delay = 60_000;
        else if (error.status !== 408) return;
      }
    } finally {
      if (!signal.aborted) onConnectionChange?.(false);
    }
    await waitToReconnect(delay, signal);
    backoff = Math.min(backoff * 2, 30_000);
  }
}
