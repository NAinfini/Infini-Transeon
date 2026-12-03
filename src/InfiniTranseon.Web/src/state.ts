import { createContext, useContext } from 'react';
import type { Language, RuntimeState, Settings } from './bridge/protocol';

export interface AppState {
  appVersion: string;
  settings: Settings;
  updateSettings: (patch: Partial<Settings>) => Promise<Settings>;
  runtime: RuntimeState;
  setRuntime: (state: RuntimeState) => void;
  languages: { source: Language[]; target: Language[] };
}

export const AppContext = createContext<AppState | null>(null);

export function useApp(): AppState {
  const value = useContext(AppContext);
  if (!value) throw new Error('AppContext missing');
  return value;
}

export const stoppedRuntime: RuntimeState = {
  phase: 'stopped',
  paused: false,
  overlayVisible: true,
  profileId: null,
  profileName: null,
  errorCode: null,
  targetClosed: false,
  localModelsOnCpu: false,
  localModelsError: null,
};

export function isActive(runtime: RuntimeState) {
  return runtime.phase === 'running' || runtime.phase === 'starting' || runtime.phase === 'stopping';
}
