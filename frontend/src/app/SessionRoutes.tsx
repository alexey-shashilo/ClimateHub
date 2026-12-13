import { useState, useSyncExternalStore, type FormEvent } from 'react';
import { Alert, Button, Center, Paper, PasswordInput, Stack, TextInput, Title } from '@mantine/core';
import { Navigate, useLocation } from 'react-router-dom';
import { ApiError, mocksEnabled } from '@shared/api/http';
import { browserSession } from '@shared/api/session';
import { AppLayout } from '@shared/components/AppLayout';

const defaultDestination = '/buildings';

function useSessionState() {
  return useSyncExternalStore(browserSession.subscribe, browserSession.getSnapshot);
}

export function ProtectedLayout() {
  const state = useSessionState();
  const { pathname, search, hash } = useLocation();
  if (mocksEnabled || state === 'authenticated') return <AppLayout />;
  return <Navigate to="/login" replace state={{ returnTo: `${pathname}${search}${hash}` }} />;
}

export function SignInPage() {
  const state = useSessionState();
  const { state: locationState } = useLocation();
  const requested = locationState?.returnTo;
  const destination = typeof requested === 'string' && /^\/(?![/\\])/.test(requested) && !requested.includes('\\')
    ? requested : defaultDestination;
  const [pending, setPending] = useState(false);
  const [error, setError] = useState('');

  if (mocksEnabled || state === 'authenticated') return <Navigate to={destination} replace />;

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    setPending(true);
    setError('');
    try {
      await browserSession.signIn(String(form.get('email')).trim(), String(form.get('password')));
    } catch (failure) {
      setError(failure instanceof ApiError && failure.status === 401 ? 'Incorrect email or password.' :
        failure instanceof ApiError && failure.status === 429 ? 'Too many attempts. Try again shortly.' :
          'Unable to sign in. Check your connection and try again.');
    } finally {
      setPending(false);
    }
  }

  return (
    <Center mih="100vh" p="md">
      <Paper withBorder p="xl" radius="md" w="100%" maw={420}>
        <Title order={1} size="h2" mb="lg">Sign in to Climate Hub</Title>
        {state === 'restoring' ? <div role="status">Restoring session...</div> : state === 'restore-error' ? (
          <Stack>
            <Alert color="red" role="alert">Could not restore your session. Check your connection and try again.</Alert>
            <Button onClick={() => void browserSession.restore()}>Retry</Button>
            <Button variant="subtle" onClick={() => void browserSession.signOut()}>Use another account</Button>
          </Stack>
        ) : (
          <form onSubmit={submit}>
            <Stack>
              {state === 'expired' && <Alert role="status">Your session expired. Sign in again to continue.</Alert>}
              {error && <Alert color="red" role="alert">{error}</Alert>}
              <TextInput name="email" label="Email" type="email" autoComplete="username" required />
              <PasswordInput name="password" label="Password" autoComplete="current-password" required />
              <Button type="submit" loading={pending}>Sign in</Button>
            </Stack>
          </form>
        )}
      </Paper>
    </Center>
  );
}
