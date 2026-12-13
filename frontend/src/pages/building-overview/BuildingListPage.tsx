import { Navigate } from 'react-router-dom';
import { useBuildings } from '@features/building-navigation/hooks';
import { buildingLoadError } from '@features/building-navigation/building-load-error';
import { Button, Stack } from '@mantine/core';

export function BuildingListPage() {
  const { data: buildings, isPending, isError, error, refetch, isFetching } = useBuildings();

  if (isPending) return <div role="status">Loading buildings...</div>;
  if (isError) return (
    <Stack align="start">
      <div role="alert">{buildingLoadError(error)}</div>
      <Button variant="light" loading={isFetching} onClick={() => void refetch()}>Retry</Button>
    </Stack>
  );
  if (buildings.length === 0) return <div>No buildings found. Create one to get started.</div>;
  return <Navigate to={`/buildings/${buildings[0].id}`} replace />;
}
