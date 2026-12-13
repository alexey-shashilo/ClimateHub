import { Alert, MantineProvider } from '@mantine/core';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Outlet, Route, Routes, useLocation } from 'react-router-dom';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { browserSession } from '@shared/api/session';
import { ApiError } from '@shared/api/http';
import { ProtectedLayout, SignInPage } from '@app/SessionRoutes';
import { BuildingListPage } from '@pages/building-overview/BuildingListPage';

const { useBuildings } = vi.hoisted(() => ({ useBuildings: vi.fn() }));
vi.mock('@features/building-navigation/hooks', () => ({ useBuildings }));
vi.mock('@shared/components/AppLayout', () => ({ AppLayout: Outlet }));
vi.mock('@shared/api/http', async (importOriginal) => ({
  ...await importOriginal<typeof import('@shared/api/http')>(),
  mocksEnabled: false,
}));

beforeEach(() => {
  vi.stubGlobal('matchMedia', () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
});

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  vi.unstubAllGlobals();
});

function CurrentLocation() {
  const { pathname, search, hash } = useLocation();
  return <Alert>{pathname}{search}{hash}</Alert>;
}

it('guards deep links, shows invalid credentials, and returns to the requested URL after login', async () => {
  const fetcher = vi.fn().mockResolvedValueOnce(Response.json({}, { status: 401 }))
    .mockResolvedValueOnce(Response.json({
      accessToken: 'access', refreshToken: 'refresh', expiresAt: new Date(Date.now() + 60_000).toISOString(),
    }))
    .mockResolvedValueOnce(new Response(null, { status: 204 }));
  vi.stubGlobal('fetch', fetcher);
  await browserSession.restore();
  render(
    <MantineProvider env="test">
      <MemoryRouter initialEntries={['/rooms/123?period=day#trend']}>
        <Routes>
          <Route path="/login" element={<SignInPage />} />
          <Route element={<ProtectedLayout />}>
            <Route path="/rooms/:roomId" element={<CurrentLocation />} />
          </Route>
        </Routes>
      </MemoryRouter>
    </MantineProvider>,
  );
  const user = userEvent.setup();
  await user.type(await screen.findByRole('textbox', { name: 'Email' }), 'person@example.com');
  await user.type(screen.getByLabelText(/^Password/), 'password');
  await user.click(screen.getByRole('button', { name: 'Sign in' }));
  expect(await screen.findByText('Incorrect email or password.')).toBeVisible();
  await user.click(screen.getByRole('button', { name: 'Sign in' }));
  expect(await screen.findByText('/rooms/123?period=day#trend')).toBeVisible();
  cleanup();
  await browserSession.signOut();
});

it.each([
  [new ApiError('Unauthorized', 401), 'Sign in to view buildings.'],
  [new ApiError('Forbidden', 403), 'You do not have permission to view buildings.'],
  [new Error('Network failed'), 'Could not load buildings. Try again.'],
])('does not present a failed buildings request as empty', async (error, message) => {
  const refetch = vi.fn();
  useBuildings.mockReturnValue({ isError: true, error, refetch });
  render(<MantineProvider env="test"><BuildingListPage /></MantineProvider>);
  expect(screen.getByRole('alert')).toHaveTextContent(message);
  expect(screen.queryByText(/No buildings found/)).not.toBeInTheDocument();
  await userEvent.click(screen.getByRole('button', { name: 'Retry' }));
  expect(refetch).toHaveBeenCalledOnce();
});

it('shows the empty buildings message after a successful empty response', () => {
  useBuildings.mockReturnValue({ data: [], isError: false, isPending: false });
  render(<MantineProvider env="test"><BuildingListPage /></MantineProvider>);
  expect(screen.getByText(/No buildings found/)).toBeVisible();
  expect(screen.queryByRole('alert')).not.toBeInTheDocument();
});
