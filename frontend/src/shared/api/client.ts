import { apiBaseUrl, mocksEnabled, readApiError } from './http';
import { browserSession } from './session';

export { ApiError } from './http';

export function createApiClient(baseUrl: string, transport: typeof browserSession.fetch = (url, init) => fetch(url, init)) {
  async function request<T>(
    method: string,
    path: string,
    body?: unknown,
    signal?: AbortSignal,
  ): Promise<T> {
    const url = `${baseUrl}${path}`;
    const response = await transport(url, {
      method,
      headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
      signal,
    });

    if (!response.ok) throw await readApiError(response);

    if (response.status === 204) return undefined as T;

    return response.json() as Promise<T>;
  }

  return {
    get: <T>(path: string, signal?: AbortSignal) => request<T>('GET', path, undefined, signal),
    post: <T>(path: string, body?: unknown, signal?: AbortSignal) =>
      request<T>('POST', path, body, signal),
    put: <T>(path: string, body?: unknown, signal?: AbortSignal) =>
      request<T>('PUT', path, body, signal),
    delete: <T>(path: string, signal?: AbortSignal) => request<T>('DELETE', path, undefined, signal),
  };
}

export type ApiClient = ReturnType<typeof createApiClient>;

let _client: ApiClient | null = null;

export function getApiClient(): ApiClient {
  if (!_client) {
    _client = createApiClient(apiBaseUrl, mocksEnabled ? undefined : browserSession.fetch);
  }
  return _client;
}
