// The page <-> host message protocol. The C# side (src/InfiniTranseon.App/Bridge/BridgeProtocol.cs)
// mirrors this file; tests/InfiniTranseon.App.Tests/BridgeContractTests.cs fails when the version,
// method names or event names drift apart.

export const PROTOCOL_VERSION = 1;

export interface RequestEnvelope {
  v: number;
  kind: 'request';
  id: string;
  method: MethodName;
  params: unknown;
}

export interface BridgeError {
  code: string;
  message?: string;
}

export type ResponseEnvelope =
  | { v: number; kind: 'response'; id: string; ok: true; result: unknown }
  | { v: number; kind: 'response'; id: string; ok: false; error: BridgeError };

export interface EventEnvelope {
  v: number;
  kind: 'event';
  event: EventName;
  data: unknown;
}

// ---- shared shapes -------------------------------------------------------------------------

export type ThemePreference = 'system' | 'light' | 'dark';
export type UiLanguage = 'en-US' | 'zh-CN';
export type HistoryRetention = 'off' | 'days30' | 'days90';
export type TriggerMode = 'continuous' | 'onHotkey';

export type HotkeyAction =
  | 'ToggleOverlay'
  | 'PauseAll'
  | 'ManualOcr'
  | 'DismissTranslation'
  | 'ToggleHistoryPanel'
  | 'ReplaySpeech'
  | 'CycleTranslationGroup'
  | 'EmergencyStop';

export interface Hotkey {
  action: HotkeyAction;
  gesture: string;
  enabled: boolean;
}

export interface Settings {
  theme: ThemePreference;
  uiLanguage: UiLanguage;
  checkUpdatesOnStartup: boolean;
  closeToTray: boolean;
  strictOffline: boolean;
  historyRetention: HistoryRetention;
  hotkeys: Hotkey[];
}

export interface Language {
  code: string;
  name: string;
}

export interface Hello {
  protocolVersion: number;
  appVersion: string;
  settings: Settings;
}

export interface CaptureTarget {
  id: string;
  name: string;
  kind: 'window' | 'display';
  processName: string | null;
  width: number;
  height: number;
  capturable: boolean;
  errorCode: string | null;
}

export interface Snapshot {
  imageUrl: string;
  width: number;
  height: number;
}

export interface Credential {
  referenceId: string;
  name: string;
  present: boolean;
}

export interface Provider {
  id: string;
  name: string;
  kind: 'cloud' | 'local' | 'custom';
  ready: boolean;
  selectable: boolean;
  translation: boolean;
  /** Accepts image input (usable as a vision OCR fallback). */
  vision: boolean;
  credentials: Credential[];
  requiresEndpoint: boolean;
  endpoint: string | null;
}

export interface ProviderTestResult {
  ok: boolean;
  text: string | null;
  latencyMs: number | null;
  errorCode: string | null;
}

export interface NormalizedRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface QuickProfile {
  /** Existing profile to update; null creates a new one. */
  profileId: string | null;
  name: string;
  targetId: string;
  regions: NormalizedRect[];
  providerId: string;
  sourceLanguage: string;
  targetLanguage: string;
  triggerMode: TriggerMode;
}

export interface ProfileSummary {
  id: string;
  name: string;
  targetName: string;
  targetAvailable: boolean;
  /** Live capture target the profile resolves to right now, when available. */
  liveTargetId: string | null;
  sourceLanguage: string;
  targetLanguage: string;
  providerId: string;
  regionCount: number;
}

/** Advanced profile editor shape: the subset of the profile the page edits. */
export interface RegionSettings {
  regionId: string;
  name: string;
  enabled: boolean;
  x: number;
  y: number;
  width: number;
  height: number;
  priority: 0 | 1 | 2 | 3;
  intervalMs: number;
  triggerMode: TriggerMode;
  translationEnabled: boolean;
  providerId: string;
  /** Profile overlay mode name, e.g. 'Replace' (in-place replacement). */
  overlayMode: string;
  /**
   * Background under in-place replacement ('Replace'): restore the game's own background (default),
   * translucent blur, or a solid colour. Other stored modes round-trip unchanged.
   */
  backgroundMode: 'Restore' | 'Translucent' | 'Solid' | string;
  blurRadius: number;
  /** #AARRGGBB or #RRGGBB; null = engine default. */
  backgroundColor: string | null;
  opacity: number;
  /** Ignored by Restore (taken from the original text). */
  outlineColor: string | null;
  outlineWidth: number;
  preferredFontSize: number;
  lockDegradation: boolean;
  visionFallbackEnabled: boolean;
  visionFallbackProviderId: string;
  visionFallbackMinimumConfidence: number;
}

export interface ProfileSettings {
  profileId: string;
  name: string;
  sourceLanguage: string;
  targetLanguage: string;
  gameName: string;
  gameDescription: string;
  historyEnabled: boolean;
  historyPanelEntryCount: number;
  speechEnabled: boolean;
  speechVoiceId: string;
  targets: { targetId: string; name: string; regions: RegionSettings[] }[];
}

export type RuntimePhase = 'stopped' | 'starting' | 'running' | 'stopping' | 'faulted';

export interface RuntimeState {
  phase: RuntimePhase;
  paused: boolean;
  overlayVisible: boolean;
  profileId: string | null;
  profileName: string | null;
  errorCode: string | null;
}

export interface HistoryItem {
  id: string;
  time: string;
  sourceText: string;
  region: string;
  translations: { label: string; provider: string; text: string }[];
}

export interface GlossaryEntry {
  source: string;
  target: string;
  notes: string;
}

export interface GlossarySuggestion {
  source: string;
  kind: string;
  occurrences: number;
}

export interface GlossaryView {
  entries: GlossaryEntry[];
  suggestions: GlossarySuggestion[];
}

export interface DiagnosticItem {
  time: string;
  severity: 'info' | 'warning' | 'error';
  code: string;
  message: string;
}

export interface Voice {
  id: string;
  name: string;
  language: string;
}

export type UpdateStatus =
  | 'idle'
  | 'checking'
  | 'upToDate'
  | 'available'
  | 'downloading'
  | 'readyToInstall'
  | 'disabledByOfflineMode'
  | 'failed';

export interface UpdateState {
  status: UpdateStatus;
  currentVersion: string;
  availableVersion: string | null;
  signed: boolean;
  errorCode: string | null;
}

// ---- methods -------------------------------------------------------------------------------

export interface Methods {
  'app.hello': { params: Record<string, never>; result: Hello };
  'app.closeChoice': { params: { choice: 'tray' | 'exit' | 'cancel'; remember: boolean }; result: null };
  'settings.get': { params: Record<string, never>; result: Settings };
  'settings.update': { params: Partial<Settings>; result: Settings };
  'languages.list': { params: Record<string, never>; result: { source: Language[]; target: Language[] } };
  'targets.list': { params: Record<string, never>; result: CaptureTarget[] };
  'targets.snapshot': { params: { targetId: string }; result: Snapshot };
  'providers.list': { params: Record<string, never>; result: Provider[] };
  'providers.setKey': { params: { providerId: string; referenceId: string | null; secret: string }; result: Provider };
  'providers.clearKey': { params: { providerId: string; referenceId: string | null }; result: Provider };
  'providers.test': {
    params: { providerId: string; sourceLanguage: string; targetLanguage: string };
    result: ProviderTestResult;
  };
  'profiles.list': { params: Record<string, never>; result: ProfileSummary[] };
  'profiles.saveQuick': { params: QuickProfile; result: { profileId: string } };
  'profiles.delete': { params: { profileId: string }; result: null };
  'profiles.get': { params: { profileId: string }; result: ProfileSettings };
  'profiles.update': { params: ProfileSettings; result: ProfileSettings };
  'runtime.state': { params: Record<string, never>; result: RuntimeState };
  'runtime.start': { params: { profileId: string }; result: RuntimeState };
  'runtime.stop': { params: Record<string, never>; result: RuntimeState };
  'runtime.setPaused': { params: { paused: boolean }; result: RuntimeState };
  'runtime.setOverlayVisible': { params: { visible: boolean }; result: RuntimeState };
  'runtime.translateNow': { params: Record<string, never>; result: null };
  'runtime.dismiss': { params: Record<string, never>; result: null };
  'runtime.toggleHistoryPanel': { params: Record<string, never>; result: { visible: boolean } };
  'runtime.replaySpeech': { params: Record<string, never>; result: { spoken: boolean } };
  'history.list': { params: { profileId: string }; result: HistoryItem[] };
  'glossary.get': { params: { profileId: string }; result: GlossaryView };
  'glossary.upsert': { params: { profileId: string; entry: GlossaryEntry; replacing: string | null }; result: GlossaryView };
  'glossary.remove': { params: { profileId: string; source: string }; result: GlossaryView };
  'glossary.suggest': { params: { profileId: string }; result: GlossaryView };
  'glossary.accept': { params: { profileId: string; source: string; target: string }; result: GlossaryView };
  'glossary.reject': { params: { profileId: string; source: string }; result: GlossaryView };
  'diagnostics.list': { params: Record<string, never>; result: DiagnosticItem[] };
  'speech.voices': { params: Record<string, never>; result: Voice[] };
  'update.state': { params: Record<string, never>; result: UpdateState };
  'update.check': { params: Record<string, never>; result: UpdateState };
  'update.respond': { params: { accept: boolean }; result: null };
  'update.install': { params: Record<string, never>; result: null };
}

export type MethodName = keyof Methods;

export const METHOD_NAMES: readonly MethodName[] = [
  'app.hello',
  'app.closeChoice',
  'settings.get',
  'settings.update',
  'languages.list',
  'targets.list',
  'targets.snapshot',
  'providers.list',
  'providers.setKey',
  'providers.clearKey',
  'providers.test',
  'profiles.list',
  'profiles.saveQuick',
  'profiles.delete',
  'profiles.get',
  'profiles.update',
  'runtime.state',
  'runtime.start',
  'runtime.stop',
  'runtime.setPaused',
  'runtime.setOverlayVisible',
  'runtime.translateNow',
  'runtime.dismiss',
  'runtime.toggleHistoryPanel',
  'runtime.replaySpeech',
  'history.list',
  'glossary.get',
  'glossary.upsert',
  'glossary.remove',
  'glossary.suggest',
  'glossary.accept',
  'glossary.reject',
  'diagnostics.list',
  'speech.voices',
  'update.state',
  'update.check',
  'update.respond',
  'update.install',
];

// ---- events (host -> page) -----------------------------------------------------------------

export interface Events {
  /** Runtime phase or controls changed. */
  'runtime.state': RuntimeState;
  /** Update service snapshot changed (checking, downloading, ready, failed). */
  'update.state': UpdateState;
  /** Startup check found a newer version: ask "Update now / Not now" and answer with update.respond. */
  'update.prompt': UpdateState;
  /** The window close button was pressed and the close-to-tray choice was never made. */
  'app.closeRequested': Record<string, never>;
  /** A deep link asked to open (and optionally start) a profile. */
  'app.openProfile': { profileId: string; start: boolean };
}

export type EventName = keyof Events;

export const EVENT_NAMES: readonly EventName[] = [
  'runtime.state',
  'update.state',
  'update.prompt',
  'app.closeRequested',
  'app.openProfile',
];
