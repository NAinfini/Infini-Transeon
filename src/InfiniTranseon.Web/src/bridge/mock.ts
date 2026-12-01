// In-page fake backend so the whole UI runs in a normal browser (npm run dev, Playwright).
// Every method in METHOD_NAMES is implemented with plausible in-memory data.
import type { Transport } from './client';
import {
  PROTOCOL_VERSION,
  type CaptureTarget,
  type EventEnvelope,
  type EventName,
  type Events,
  type GlossaryView,
  type Methods,
  type MethodName,
  type ProfileSettings,
  type ProfileSummary,
  type Provider,
  type ResponseEnvelope,
  type RuntimeState,
  type Settings,
  type UpdateState,
} from './protocol';
import { drawFakeScene } from './mockScene';

type Handler<M extends MethodName> = (params: Methods[M]['params']) => Methods[M]['result'] | Promise<Methods[M]['result']>;

class MockError extends Error {
  constructor(readonly code: string) {
    super(code);
  }
}

const uuid = () => crypto.randomUUID();
const delay = (ms: number) => new Promise((r) => setTimeout(r, ms));

export function createMockTransport(): Transport {
  const query = new URLSearchParams(window.location.search);
  let listener: (m: ResponseEnvelope | EventEnvelope) => void = () => {};
  const emit = <E extends EventName>(event: E, data: Events[E]) =>
    setTimeout(() => listener({ v: PROTOCOL_VERSION, kind: 'event', event, data }), 0);

  const settings: Settings = {
    theme: (query.get('theme') as Settings['theme']) ?? 'system',
    uiLanguage: (query.get('lang') as Settings['uiLanguage']) ?? 'en-US',
    checkUpdatesOnStartup: true,
    closeToTray: true,
    strictOffline: false,
    historyRetention: 'days30',
    hotkeys: [
      { action: 'ToggleOverlay', gesture: 'Ctrl+Alt+O', enabled: true },
      { action: 'PauseAll', gesture: 'Ctrl+Alt+P', enabled: true },
      { action: 'ManualOcr', gesture: 'Ctrl+Alt+T', enabled: true },
      { action: 'DismissTranslation', gesture: 'Ctrl+Alt+D', enabled: true },
      { action: 'ToggleHistoryPanel', gesture: 'Ctrl+Alt+H', enabled: true },
      { action: 'ReplaySpeech', gesture: 'Ctrl+Alt+R', enabled: true },
      { action: 'CycleTranslationGroup', gesture: 'Ctrl+Alt+G', enabled: false },
      { action: 'EmergencyStop', gesture: 'Ctrl+Alt+Shift+X', enabled: true },
    ],
  };

  const targets: CaptureTarget[] = [
    { id: uuid(), name: 'Elden Ring', kind: 'window', processName: 'eldenring.exe', width: 2560, height: 1440, capturable: true, errorCode: null },
    { id: uuid(), name: 'Persona 5 Royal', kind: 'window', processName: 'P5R.exe', width: 1920, height: 1080, capturable: true, errorCode: null },
    { id: uuid(), name: 'Final Fantasy XIV', kind: 'window', processName: 'ffxiv_dx11.exe', width: 1920, height: 1080, capturable: false, errorCode: 'capture.target.protected' },
    { id: uuid(), name: 'Untitled - Notepad', kind: 'window', processName: 'notepad.exe', width: 1280, height: 720, capturable: true, errorCode: null },
    { id: uuid(), name: 'Display 1 (primary)', kind: 'display', processName: null, width: 2560, height: 1440, capturable: true, errorCode: null },
  ];

  const providers: Provider[] = [
    { id: 'deepl', name: 'DeepL', kind: 'cloud', ready: false, selectable: true, translation: true, vision: false, credentials: [{ referenceId: 'deepl.apiKey', name: 'API key', present: false }], requiresEndpoint: false, endpoint: null },
    { id: 'openai', name: 'OpenAI', kind: 'cloud', ready: false, selectable: true, translation: true, vision: true, credentials: [{ referenceId: 'openai.apiKey', name: 'API key', present: false }], requiresEndpoint: false, endpoint: 'https://api.openai.com/v1' },
    { id: 'google', name: 'Google Translate', kind: 'cloud', ready: false, selectable: true, translation: true, vision: false, credentials: [{ referenceId: 'google.apiKey', name: 'API key', present: false }], requiresEndpoint: false, endpoint: null },
    { id: 'local.nllb', name: 'Offline model (NLLB)', kind: 'local', ready: false, selectable: false, translation: true, vision: false, credentials: [], requiresEndpoint: false, endpoint: null },
  ];

  const profiles: (ProfileSettings & { providerId: string; targetLiveId: string | null })[] = [];
  if (query.has('profiles')) {
    profiles.push(makeProfile('Persona 5 Royal', targets[1].id, [{ x: 0.1, y: 0.7, width: 0.8, height: 0.22 }], 'deepl', 'ja', 'en', 'continuous'));
    profiles.push(makeProfile('Ys VIII', null, [{ x: 0, y: 0, width: 1, height: 1 }], 'deepl', 'ja', 'en', 'onHotkey'));
  }

  const glossaries = new Map<string, GlossaryView>();
  let runtime: RuntimeState = { phase: 'stopped', paused: false, overlayVisible: true, profileId: null, profileName: null, errorCode: null };
  let update: UpdateState = { status: 'idle', currentVersion: '0.2.0', availableVersion: null, signed: false, errorCode: null };

  function makeProfile(
    name: string,
    liveId: string | null,
    rects: { x: number; y: number; width: number; height: number }[],
    providerId: string,
    source: string,
    target: string,
    triggerMode: 'continuous' | 'onHotkey',
  ) {
    return {
      profileId: uuid(),
      name,
      sourceLanguage: source,
      targetLanguage: target,
      gameName: name,
      gameDescription: '',
      historyEnabled: true,
      historyPanelEntryCount: 8,
      speechEnabled: false,
      speechVoiceId: '',
      providerId,
      targetLiveId: liveId,
      targets: [
        {
          targetId: uuid(),
          name,
          regions: rects.map((r, i) => ({
            regionId: uuid(),
            name: rects.length === 1 && r.width === 1 ? 'Whole window' : `Area ${i + 1}`,
            enabled: true,
            ...r,
            priority: 0 as const,
            intervalMs: 250,
            triggerMode,
            translationEnabled: true,
            providerId,
            overlayMode: 'Replace',
            backgroundMode: 'Restore',
            blurRadius: 8,
            backgroundColor: null,
            opacity: 0.85,
            outlineColor: null,
            outlineWidth: 1,
            preferredFontSize: 24,
            lockDegradation: false,
            visionFallbackEnabled: false,
            visionFallbackProviderId: '',
            visionFallbackMinimumConfidence: 0.6,
          })),
        },
      ],
    };
  }

  const summary = (p: (typeof profiles)[number]): ProfileSummary => ({
    id: p.profileId,
    name: p.name,
    targetName: p.targets[0]?.name ?? p.name,
    targetAvailable: p.targetLiveId !== null,
    liveTargetId: p.targetLiveId,
    sourceLanguage: p.sourceLanguage,
    targetLanguage: p.targetLanguage,
    providerId: p.providerId,
    regionCount: p.targets.reduce((n, t) => n + t.regions.length, 0),
  });

  const findProfile = (id: string) => {
    const p = profiles.find((x) => x.profileId === id);
    if (!p) throw new MockError('profile.notFound');
    return p;
  };
  const findProvider = (id: string) => {
    const p = providers.find((x) => x.id === id);
    if (!p) throw new MockError('provider.notFound');
    return p;
  };
  const refreshReady = (p: Provider) => {
    p.ready = p.selectable && p.credentials.every((c) => c.present);
  };
  const glossary = (id: string) => {
    let g = glossaries.get(id);
    if (!g) {
      g = { entries: [{ source: 'Morgana', target: 'Morgana', notes: 'Cat. Keep the name.' }], suggestions: [] };
      glossaries.set(id, g);
    }
    return g;
  };
  const setRuntime = (next: Partial<RuntimeState>) => {
    runtime = { ...runtime, ...next };
    emit('runtime.state', runtime);
    return runtime;
  };
  const setUpdate = (next: Partial<UpdateState>) => {
    update = { ...update, ...next };
    emit('update.state', update);
    return update;
  };

  const sourceLanguages = (zh: boolean) => [
    { code: 'auto', name: zh ? '自动检测' : 'Detect automatically' },
    ...targetLanguages(zh),
  ];
  const targetLanguages = (zh: boolean) =>
    [
      ['zh-Hans', 'Chinese (Simplified)', '简体中文'],
      ['zh-Hant', 'Chinese (Traditional)', '繁体中文'],
      ['en', 'English', '英语'],
      ['ja', 'Japanese', '日语'],
      ['ko', 'Korean', '韩语'],
      ['fr', 'French', '法语'],
      ['de', 'German', '德语'],
      ['es', 'Spanish', '西班牙语'],
      ['ru', 'Russian', '俄语'],
    ].map(([code, en, cn]) => ({ code, name: zh ? cn : en }));

  const handlers: { [M in MethodName]: Handler<M> } = {
    'app.hello': () => ({ protocolVersion: PROTOCOL_VERSION, appVersion: update.currentVersion, settings }),
    'app.closeChoice': () => null,
    'settings.get': () => settings,
    'settings.update': (patch) => Object.assign(settings, patch),
    'languages.list': () => {
      const zh = settings.uiLanguage === 'zh-CN';
      return { source: sourceLanguages(zh), target: targetLanguages(zh) };
    },
    'targets.list': async () => {
      await delay(150);
      return targets;
    },
    'targets.snapshot': async ({ targetId }) => {
      const t = targets.find((x) => x.id === targetId);
      if (!t) throw new MockError('capture.target.notFound');
      if (!t.capturable) throw new MockError('capture.stillFrame.unavailable');
      await delay(200);
      const width = 1280;
      const height = Math.round((1280 * t.height) / t.width);
      return { imageUrl: drawFakeScene(t.name, width, height), width, height };
    },
    'providers.list': () => providers,
    'providers.setKey': ({ providerId, referenceId, secret }) => {
      const p = findProvider(providerId);
      if (!secret.trim()) throw new MockError('provider.secret.empty');
      p.credentials.forEach((c) => {
        if (!referenceId || c.referenceId === referenceId) c.present = true;
      });
      refreshReady(p);
      return p;
    },
    'providers.clearKey': ({ providerId, referenceId }) => {
      const p = findProvider(providerId);
      p.credentials.forEach((c) => {
        if (!referenceId || c.referenceId === referenceId) c.present = false;
      });
      refreshReady(p);
      return p;
    },
    'providers.test': async ({ providerId, targetLanguage }) => {
      const p = findProvider(providerId);
      await delay(400);
      if (!p.ready) return { ok: false, text: null, latencyMs: null, errorCode: 'provider.credential.missing' };
      const text = targetLanguage.startsWith('zh') ? '你好，冒险者。' : 'Hello, adventurer.';
      return { ok: true, text, latencyMs: 312, errorCode: null };
    },
    'profiles.list': () => profiles.map(summary),
    'profiles.saveQuick': (q) => {
      const target = targets.find((t) => t.id === q.targetId);
      if (!target) throw new MockError('capture.target.notFound');
      findProvider(q.providerId);
      const existing = q.profileId ? findProfile(q.profileId) : profiles.find((p) => p.name === q.name);
      const fresh = makeProfile(q.name, target.id, q.regions, q.providerId, q.sourceLanguage, q.targetLanguage, q.triggerMode);
      if (existing) {
        Object.assign(existing, { ...fresh, profileId: existing.profileId });
        return { profileId: existing.profileId };
      }
      profiles.push(fresh);
      return { profileId: fresh.profileId };
    },
    'profiles.delete': ({ profileId }) => {
      const i = profiles.findIndex((p) => p.profileId === profileId);
      if (i >= 0) profiles.splice(i, 1);
      return null;
    },
    'profiles.get': ({ profileId }) => {
      const { providerId: _p, targetLiveId: _t, ...rest } = findProfile(profileId);
      return structuredClone(rest);
    },
    'profiles.update': (next) => {
      const p = findProfile(next.profileId);
      for (const r of next.targets.flatMap((t) => t.regions)) {
        if (r.visionFallbackEnabled && !r.visionFallbackProviderId)
          throw new MockError('profile.ocr.visionFallbackProviderRequired');
        if (r.visionFallbackEnabled && settings.strictOffline) throw new MockError('profile.offline.visionFallback');
      }
      Object.assign(p, structuredClone(next));
      return next;
    },
    'runtime.state': () => runtime,
    'runtime.start': async ({ profileId }) => {
      const p = findProfile(profileId);
      if (!findProvider(p.providerId).ready) throw new MockError('runtime.provider.notReady');
      setRuntime({ phase: 'starting', profileId, profileName: p.name, errorCode: null, paused: false });
      await delay(500);
      return setRuntime({ phase: 'running' });
    },
    'runtime.stop': async () => {
      setRuntime({ phase: 'stopping' });
      await delay(250);
      return setRuntime({ phase: 'stopped', profileId: null, profileName: null, paused: false });
    },
    'runtime.setPaused': ({ paused }) => setRuntime({ paused }),
    'runtime.setOverlayVisible': ({ visible }) => setRuntime({ overlayVisible: visible }),
    'runtime.translateNow': () => null,
    'runtime.dismiss': () => null,
    'runtime.toggleHistoryPanel': () => ({ visible: true }),
    'runtime.replaySpeech': () => ({ spoken: false }),
    'history.list': ({ profileId }) => {
      findProfile(profileId);
      return [
        { id: uuid(), time: new Date().toISOString(), sourceText: 'ようこそ、怪盗団へ。', region: 'Dialogue', translations: [{ label: 'Main', provider: 'DeepL', text: 'Welcome to the Phantom Thieves.' }] },
        { id: uuid(), time: new Date(Date.now() - 60000).toISOString(), sourceText: 'モルガナ：今夜はもう寝ようぜ。', region: 'Dialogue', translations: [{ label: 'Main', provider: 'DeepL', text: "Morgana: Let's call it a night." }] },
      ];
    },
    'glossary.get': ({ profileId }) => glossary(profileId),
    'glossary.upsert': ({ profileId, entry, replacing }) => {
      const g = glossary(profileId);
      g.entries = g.entries.filter((e) => e.source !== (replacing ?? entry.source)).concat(entry);
      return g;
    },
    'glossary.remove': ({ profileId, source }) => {
      const g = glossary(profileId);
      g.entries = g.entries.filter((e) => e.source !== source);
      return g;
    },
    'glossary.suggest': ({ profileId }) => {
      const g = glossary(profileId);
      if (runtime.phase !== 'running') throw new MockError('engine.runtime.notRunning');
      g.suggestions = [
        { source: '明智吾郎', kind: 'Person', occurrences: 6 },
        { source: 'ルブラン', kind: 'Place', occurrences: 4 },
      ].filter((s) => !g.entries.some((e) => e.source === s.source));
      return g;
    },
    'glossary.accept': ({ profileId, source, target }) => {
      const g = glossary(profileId);
      g.suggestions = g.suggestions.filter((s) => s.source !== source);
      g.entries = g.entries.concat({ source, target, notes: '' });
      return g;
    },
    'glossary.reject': ({ profileId, source }) => {
      const g = glossary(profileId);
      g.suggestions = g.suggestions.filter((s) => s.source !== source);
      return g;
    },
    'diagnostics.list': () => [
      { time: new Date().toISOString(), severity: 'info', code: 'app.startup', message: 'Infini-Transeon started.' },
      { time: new Date(Date.now() - 120000).toISOString(), severity: 'warning', code: 'update.checkFailed', message: 'Could not check for updates. Will try again next launch.' },
    ],
    'speech.voices': () => [
      { id: 'voice.en.aria', name: 'Microsoft Aria', language: 'en-US' },
      { id: 'voice.zh.xiaoxiao', name: 'Microsoft Xiaoxiao', language: 'zh-CN' },
    ],
    'update.state': () => update,
    'update.check': async () => {
      setUpdate({ status: 'checking' });
      await delay(500);
      return setUpdate({ status: 'upToDate' });
    },
    'update.respond': async ({ accept }) => {
      if (!accept) return null;
      setUpdate({ status: 'downloading' });
      await delay(1500);
      setUpdate({ status: 'readyToInstall' });
      return null;
    },
    'update.install': () => null,
  };

  if (query.has('update')) {
    setTimeout(() => {
      update = { ...update, status: 'available', availableVersion: '0.3.0', signed: query.get('update') !== 'unsigned' };
      emit('update.prompt', update);
    }, 300);
  }

  return {
    onMessage: (l) => {
      listener = l;
    },
    send: (request) => {
      const handler = handlers[request.method] as Handler<MethodName> | undefined;
      void (async () => {
        await delay(30);
        try {
          if (!handler) throw new MockError('bridge.method.unknown');
          const result = await handler(request.params as never);
          listener({ v: PROTOCOL_VERSION, kind: 'response', id: request.id, ok: true, result: structuredClone(result) });
        } catch (error) {
          const code = error instanceof MockError ? error.code : 'mock.failure';
          listener({ v: PROTOCOL_VERSION, kind: 'response', id: request.id, ok: false, error: { code, message: String(error) } });
        }
      })();
    },
  };
}
