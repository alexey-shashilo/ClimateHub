import type { ApiProblemDetails } from '@shared/contracts';

export const apiBaseUrl = (import.meta.env.VITE_API_BASE_URL ?? '').replace(/\/$/, '');
export const mocksEnabled = import.meta.env.DEV && (import.meta.env.VITE_ENABLE_MOCKS ?? 'true') === 'true';

export class ApiError extends Error {
  public readonly status: number;
  public readonly details: ApiProblemDetails | null;

  constructor(message: string, status: number, details: ApiProblemDetails | null = null) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.details = details;
  }

  get errorCode(): string | undefined {
    return this.details?.errorCode ?? this.details?.title;
  }
}

export async function readApiError(response: Response) {
  const details = await response.json().catch(() => null) as ApiProblemDetails | null;
  return new ApiError(details?.detail || response.statusText || `HTTP ${response.status}`, response.status, details);
}
