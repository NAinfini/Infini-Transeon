import { useCallback, useEffect, useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { ProfileSummary } from '../bridge/protocol';

/** Profile list plus the currently selected profile, shared by the per-profile Advanced sections. */
export function useProfiles() {
  const [profiles, setProfiles] = useState<ProfileSummary[] | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const reload = useCallback(async () => {
    try {
      const list = await call('profiles.list', {});
      setProfiles(list);
      setSelected((current) => (current && list.some((p) => p.id === current) ? current : list[0]?.id ?? null));
    } catch (e) {
      setError(errorCode(e));
      setProfiles([]);
    }
  }, []);
  useEffect(() => {
    void reload();
  }, [reload]);
  return { profiles, selected, setSelected, reload, error };
}
