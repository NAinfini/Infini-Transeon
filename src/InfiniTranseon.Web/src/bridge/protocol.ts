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
/** Which engine reads text on this PC: 'automatic' is Windows where it has the language, else PP-OCR balanced. */
export type OcrBackend = 'automatic' | 'windows' | 'local' | 'localAccurate';
/** Local text recognition tiers: Windows (fast), PP-OCRv6 small on the CPU (balanced), PaddleOCR-VL on the GPU (accurate). */
export type OcrTier = 'fast' | 'balanced' | 'accurate';

export type HotkeyAction =
  | 'ToggleOverlay'
  | 'PauseAll'
  | 'ManualOcr'
  | 'DismissTranslation'
  | 'ToggleHistoryPanel'
  | 'ReplaySpeech'
  | 'CycleTranslationGroup'
  | 'EmergencyStop';

export type HotkeyScope = 'allRunningTargets' | 'foregroundMatchingTarget' | 'specificTargetGroup';

export interface HotkeyTargetRef {
  profileId: string;
  profileTargetId: string;
}

export interface Hotkey {
  action: HotkeyAction;
  gesture: string;
  enabled: boolean;
  /** Which running games the hotkey acts on. */
  scope: HotkeyScope;
  /** The games of a 'specificTargetGroup' scope. */
  targets: HotkeyTargetRef[];
}

/** A game window a hotkey can be limited to. */
export interface HotkeyTarget extends HotkeyTargetRef {
  profileName: string;
  targetName: string;
}

export interface Settings {
  theme: ThemePreference;
  uiLanguage: UiLanguage;
  checkUpdatesOnStartup: boolean;
  closeToTray: boolean;
  strictOffline: boolean;
  historyRetention: HistoryRetention;
  hotkeys: Hotkey[];
  ocrBackend: OcrBackend;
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
  defaultEndpoint: string | null;
  canOverrideEndpoint: boolean;
  model: string | null;
  defaultModel: string | null;
  canOverrideModel: boolean;
  reasoningEffort: ReasoningEffort | null;
  canOverrideReasoningEffort: boolean;
  /** A cloud text recognition (OCR) service rather than a translator. */
  ocr: boolean;
  /** The catalog package a local translator runs; null for online services. */
  modelId: string | null;
  modelVersion: string | null;
}

export type ReasoningEffort = 'low' | 'medium' | 'high';

export type LocalModelState = 'notInstalled' | 'installed' | 'runtimeUnavailable' | 'corrupt' | 'uncatalogued';

/** A downloadable local translation or OCR package from the signed model catalog. */
export interface LocalModel {
  modelId: string;
  version: string;
  name: string;
  kind: 'translation' | 'ocr';
  state: LocalModelState;
  downloadBytes: number;
  license: string;
  runtime: string;
  sourceLanguages: string[];
  targetLanguages: string[];
  canInstall: boolean;
  canRemove: boolean;
  /** Where the catalog offers a choice of models: the quick one, the middle one or the careful one. */
  tier: 'fast' | 'balanced' | 'accurate' | null;
  /** Practical with a graphics card; slow on the CPU alone. */
  prefersGpu: boolean;
}

export interface LocalModels {
  catalogState: 'available' | 'missing' | 'invalid';
  /** The catalog verifier's own description of what failed, verbatim. */
  problem: string | null;
  strictOffline: boolean;
  models: LocalModel[];
}

export interface ModelProgress {
  modelId: string;
  version: string;
  file: string;
  completedFiles: number;
  totalFiles: number;
  bytesReceived: number;
  totalBytes: number;
}

export interface OcrTestResult {
  text: string;
  latencyMs: number;
  /** The OCR language that actually ran ("auto" follows Windows' display languages). */
  engineLanguage: string | null;
}

/**
 * The local text recognition for a source language at one tier: Windows (recognizerTag is the pack
 * it holds) or PP-OCR (models are the packages it needs); 'none' when Windows has no recognizer for
 * the language (fast) or the catalog has no PP-OCR recognizer for it (balanced, accurate).
 */
export interface OcrPlan {
  engine: 'windows' | 'ppocr' | 'none';
  recognizerTag: string | null;
  models: LocalModel[];
  tier: OcrTier;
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
  /** Cloud OCR service the areas read with; null reads on this PC. */
  ocrProviderId: string | null;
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
  /** Every translation channel of the area, in all translation groups. */
  channels: Channel[];
}

/** One translation of an area: its service, refinement steps and fallbacks. */
export interface Channel {
  channelId: string;
  translationGroupId: string;
  providerId: string;
  label: string;
  enabled: boolean;
  /** Up to two AI services that polish the first translation, in order. */
  refinementProviderIds: string[];
  /** Up to two services tried when the main one fails. */
  fallbackProviderIds: string[];
  retryCount: number;
  attemptTimeoutMs: number;
  includeGameContext: boolean;
  includeRecentContext: boolean;
  memoryCache: boolean;
  persistentCache: boolean;
}

export interface TranslationGroup {
  id: string;
  name: string;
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
  /** Alternative sets of channels; the hotkey switches between them while translating. */
  translationGroups: TranslationGroup[];
  activeTranslationGroupId: string;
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
  /** Running, but every game window of the profile has closed; nothing is captured. */
  targetClosed: boolean;
  /** Local models run on the CPU: no usable GPU, or local OCR fell back from the GPU vision model. */
  localModelsOnCpu: boolean;
  /** Why the local model worker did not start (an error code); local translation fails until then. */
  localModelsError: string | null;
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

export interface StylePrompt {
  version: number;
  name: string;
  template: string;
  createdAt: string;
}

export interface GlossaryView {
  entries: GlossaryEntry[];
  suggestions: GlossarySuggestion[];
  /** Style prompt versions for AI translators, newest first. */
  stylePrompts: StylePrompt[];
  activeStylePrompt: number;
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
  /** A small still frame for the window list. */
  'targets.thumbnail': { params: { targetId: string }; result: Snapshot };
  /** Reads one area of a still frame taken now with the runtime's OCR. */
  'ocr.test': { params: { targetId: string; region: NormalizedRect; sourceLanguage: string }; result: OcrTestResult };
  /** Without a tier: the saved choice. */
  'ocr.plan': { params: { sourceLanguage: string; tier?: OcrTier }; result: OcrPlan };
  'hotkeys.targets': { params: Record<string, never>; result: HotkeyTarget[] };
  'providers.list': { params: Record<string, never>; result: Provider[] };
  'providers.setKey': { params: { providerId: string; referenceId: string | null; secret: string }; result: Provider };
  'providers.clearKey': { params: { providerId: string; referenceId: string | null }; result: Provider };
  'providers.test': {
    params: { providerId: string; sourceLanguage: string; targetLanguage: string };
    result: ProviderTestResult;
  };
  /** Endpoint/model overrides; null restores the default. apiKey is needed when the endpoint moves to another host. */
  'providers.configure': {
    params: {
      providerId: string;
      endpoint: string | null;
      model: string | null;
      reasoningEffort: ReasoningEffort | null;
      apiKey: string | null;
    };
    result: Provider;
  };
  /** Adds an OpenAI-compatible service with its key. */
  'providers.addCustom': {
    params: { name: string; endpoint: string; model: string; reasoningEffort: ReasoningEffort | null; apiKey: string };
    result: Provider;
  };
  /** Removes a user-added service and its stored key. */
  'providers.remove': { params: { providerId: string }; result: null };
  /** Asks for a REST adapter file (.json) and imports it; provider is null when cancelled. */
  'providers.importAdapter': { params: Record<string, never>; result: { provider: Provider | null } };
  'models.list': { params: Record<string, never>; result: LocalModels };
  /** Downloads and verifies a package; the page confirms size and licence first. Progress: models.progress. */
  'models.install': { params: { modelId: string; version: string }; result: LocalModels };
  'models.remove': { params: { modelId: string; version: string }; result: LocalModels };
  'models.cancel': { params: Record<string, never>; result: null };
  'profiles.list': { params: Record<string, never>; result: ProfileSummary[] };
  'profiles.saveQuick': { params: QuickProfile; result: { profileId: string } };
  'profiles.delete': { params: { profileId: string }; result: null };
  'profiles.get': { params: { profileId: string }; result: ProfileSettings };
  'profiles.update': { params: ProfileSettings; result: ProfileSettings };
  /** Saves a versioned archive (.itrprofile) without keys, history, screenshots, models or personal paths. */
  'profiles.export': { params: { profileId: string }; result: { saved: boolean } };
  /** profileId is null when the file dialog was cancelled. */
  'profiles.import': { params: Record<string, never>; result: { profileId: string | null } };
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
  /** Merges a glossary file (.itrglossary); null when the file dialog was cancelled. */
  'glossary.import': { params: { profileId: string }; result: GlossaryView | null };
  'glossary.export': { params: { profileId: string }; result: { saved: boolean } };
  /** Saves a new style prompt version and makes it active. */
  'glossary.savePrompt': { params: { profileId: string; name: string; template: string }; result: GlossaryView };
  'glossary.activatePrompt': { params: { profileId: string; version: number }; result: GlossaryView };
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
  'targets.thumbnail',
  'ocr.test',
  'ocr.plan',
  'hotkeys.targets',
  'providers.list',
  'providers.setKey',
  'providers.clearKey',
  'providers.test',
  'providers.configure',
  'providers.addCustom',
  'providers.remove',
  'providers.importAdapter',
  'models.list',
  'models.install',
  'models.remove',
  'models.cancel',
  'profiles.list',
  'profiles.saveQuick',
  'profiles.delete',
  'profiles.get',
  'profiles.update',
  'profiles.export',
  'profiles.import',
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
  'glossary.import',
  'glossary.export',
  'glossary.savePrompt',
  'glossary.activatePrompt',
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
  /** Download progress of models.install. */
  'models.progress': ModelProgress;
}

export type EventName = keyof Events;

export const EVENT_NAMES: readonly EventName[] = [
  'runtime.state',
  'update.state',
  'update.prompt',
  'app.closeRequested',
  'app.openProfile',
  'models.progress',
];
