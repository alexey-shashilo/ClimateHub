import { useEffect, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { mocksEnabled } from '@shared/api/http';
import { queryKeys } from './query-keys';
import { streamEnvironmentEvents } from './sse-realtime';

export function useRealtimeEnvironment(roomId?: string) {
  const queryClient = useQueryClient();
  const [connectedRoom, setConnectedRoom] = useState<string>();
  useEffect(() => {
    if (!roomId || mocksEnabled) return;
    const controller = new AbortController();
    setConnectedRoom(undefined);
    const invalidate = () => {
      void queryClient.invalidateQueries({
        queryKey: queryKeys.rooms.environment(roomId),
        exact: true,
        refetchType: 'active',
      });
    };
    void streamEnvironmentEvents(controller.signal, (event) => {
      if (event.roomId === roomId && !controller.signal.aborted) invalidate();
    }, (connected, refreshSnapshot) => {
      setConnectedRoom(connected ? roomId : undefined);
      if (refreshSnapshot) invalidate();
    });

    return () => controller.abort();
  }, [roomId, queryClient]);
  return mocksEnabled || (!!roomId && connectedRoom === roomId);
}
