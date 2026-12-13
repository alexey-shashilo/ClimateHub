import { useEffect } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { mocksEnabled } from '@shared/api/http';
import { queryKeys } from './query-keys';
import { streamEnvironmentEvents } from './sse-realtime';

export function useRealtimeEnvironment(roomId?: string) {
  const queryClient = useQueryClient();
  useEffect(() => {
    if (!roomId || mocksEnabled) return;
    const controller = new AbortController();
    void streamEnvironmentEvents(controller.signal, (event) => {
      if (event.roomId !== roomId || controller.signal.aborted) return;

      // Invalidate environment cache for this room — triggers refetch
      void queryClient.invalidateQueries({
        queryKey: queryKeys.rooms.environment(roomId),
        exact: true,
        refetchType: 'active',
      });
    });

    return () => controller.abort();
  }, [roomId, queryClient]);
}
