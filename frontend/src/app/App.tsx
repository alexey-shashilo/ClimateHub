import { useEffect, useState } from 'react';
import { RouterProvider } from 'react-router-dom';
import { Alert, LoadingOverlay, Box } from '@mantine/core';
import { ThemeProvider } from '@shared/theme/ThemeProvider';
import { browserSession } from '@shared/api/session';
import { mocksEnabled } from '@shared/api/http';
import { queryClient } from './queryClient';
import { router } from './router';

let mockStartup: Promise<unknown> | undefined;

export function App() {
  const [ready, setReady] = useState(false);
  const [startupFailed, setStartupFailed] = useState(false);

  useEffect(() => {
    const unsubscribe = mocksEnabled ? undefined : browserSession.subscribe(() => {
      const state = browserSession.getSnapshot();
      if (state === 'signed-out' || state === 'expired') queryClient.clear();
    });
    async function init() {
      try {
        if (mocksEnabled) {
          mockStartup ??= import('@mocks/browser').then(({ worker }) =>
            worker.start({ onUnhandledRequest: 'bypass' }),
          );
          await mockStartup;
        }
        setReady(true);
      } catch (error) {
        console.error('Mock API startup failed', error);
        setStartupFailed(true);
      }
    }
    void init();
    if (!mocksEnabled) void browserSession.restore();
    return unsubscribe;
  }, []);

  if (!ready) {
    return (
      <ThemeProvider>
        <Box h="100vh">
          {startupFailed ? (
            <Alert color="red" role="alert" title="Mock API could not start">
              Open localhost and start the frontend with npm run dev. To use a running backend, set VITE_ENABLE_MOCKS=false.
            </Alert>
          ) : <LoadingOverlay visible />}
        </Box>
      </ThemeProvider>
    );
  }

  return (
    <ThemeProvider>
      <RouterProvider router={router} />
    </ThemeProvider>
  );
}
