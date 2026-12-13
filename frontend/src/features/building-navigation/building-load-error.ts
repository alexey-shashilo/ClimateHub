import { ApiError } from '@shared/api/http';

export function buildingLoadError(error: unknown) {
  if (error instanceof ApiError) {
    if (error.status === 401) return 'Sign in to view buildings.';
    if (error.status === 403) return 'You do not have permission to view buildings.';
  }
  return 'Could not load buildings. Try again.';
}
